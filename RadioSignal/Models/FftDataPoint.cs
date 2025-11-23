using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RadioSignal.Models
{
    /// <summary>
    /// Model for the FFT Output (Frequency Domain Data)
    /// </summary>
    public class FftDataPoint
    {
        public double Frequency { get; set; } // The center frequency bin
        public double Magnitude { get; set; } // The power/magnitude (e.g., in dBm)
    }
}
