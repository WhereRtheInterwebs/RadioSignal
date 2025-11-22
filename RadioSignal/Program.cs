using nethackrf;
using static RadioSignal.Timings;

namespace RadioSignal
{
    public static class Program
    {
        public static async Task Main(string[] args)
        {
            using var pipeline = new SignalPipeline(315);

            await pipeline.TransmitCode(GenerateCameTimings(0xbb8));
            await pipeline.TransmitCode(GeneratePrincetonTimings(0xCC24C1));

            //await pipeline.ReceiveCode();
        }
    }
}