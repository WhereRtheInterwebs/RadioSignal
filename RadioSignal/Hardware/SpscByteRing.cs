using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace RadioSignal.Hardware
{
    /// <summary>
    /// Lock-free single-producer / single-consumer byte ring on a pinned buffer. One thread writes (the libusb
    /// callback for RX, the app for TX) and one thread reads; neither ever waits on the other's lock, so the USB
    /// callback stays a plain block copy. Positions are monotonic 64-bit byte counts.
    /// </summary>
    internal sealed unsafe class SpscByteRing
    {
        private readonly byte[] _buffer;
        private readonly byte* _ptr;
        private readonly int _capacity;
        private long _head; // total bytes written (producer)
        private long _tail; // total bytes read (consumer)

        public SpscByteRing(int capacity)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            _capacity = capacity;
            _buffer = GC.AllocateUninitializedArray<byte>(capacity, pinned: true);
            _ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_buffer));
        }

        public int Capacity => _capacity;

        /// <summary>Bytes written but not yet read.</summary>
        public long Count => Volatile.Read(ref _head) - Volatile.Read(ref _tail);

        public long Free => _capacity - Count;

        public long TotalWritten => Volatile.Read(ref _head);

        public long TotalRead => Volatile.Read(ref _tail);

        /// <summary>Producer only. Caller guarantees <paramref name="length"/> &lt;= <see cref="Free"/>.</summary>
        public void Write(byte* source, int length)
        {
            long head = _head;
            int pos = (int)(head % _capacity);
            int first = Math.Min(length, _capacity - pos);
            Buffer.MemoryCopy(source, _ptr + pos, first, first);
            if (length > first)
                Buffer.MemoryCopy(source + first, _ptr, length - first, length - first);
            Volatile.Write(ref _head, head + length); // publish after the data is in place
        }

        /// <summary>Consumer only. Copies up to <paramref name="maxLength"/> bytes; returns how many.</summary>
        public int Read(byte* destination, int maxLength)
        {
            long tail = _tail;
            int count = (int)Math.Min(maxLength, Volatile.Read(ref _head) - tail);
            if (count <= 0)
                return 0;
            int pos = (int)(tail % _capacity);
            int first = Math.Min(count, _capacity - pos);
            Buffer.MemoryCopy(_ptr + pos, destination, first, first);
            if (count > first)
                Buffer.MemoryCopy(_ptr, destination + first, count - first, count - first);
            Volatile.Write(ref _tail, tail + count); // release the space after the data is copied out
            return count;
        }
    }
}
