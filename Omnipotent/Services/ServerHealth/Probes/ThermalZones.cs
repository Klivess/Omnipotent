using System.Runtime.InteropServices;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>
    /// The temperatures a mainboard hands to Windows. Read through a performance counter, which answers within this
    /// process, rather than through WMI, which starts another one. Many machines report none, and some a made-up one.
    /// </summary>
    internal sealed class ThermalZones : IDisposable
    {
        private const string TenthsOfKelvin = @"\Thermal Zone Information(*)\High Precision Temperature";
        private readonly CounterArray counter;
        private readonly HashSet<string> moved = new();
        private readonly Dictionary<string, double> firstSeen = new();

        public ThermalZones(string path = TenthsOfKelvin) => counter = new CounterArray(path);

        /// <summary>Set when a sensor was left out because it only ever gives a stock figure.</summary>
        public bool OnlyMadeUp { get; private set; }
        internal bool Opened => counter.Opened;

        public List<TemperatureReading> Read()
        {
            var zones = counter.Read().Select(z => (z.Name, Celsius: z.Value / 10 - 273.15)).Where(z => DiskList.Plausible(z.Celsius)).ToList();
            var real = zones.Where(z => IsReal(z.Name, z.Celsius)).OrderBy(z => z.Name, StringComparer.Ordinal).ToList();
            OnlyMadeUp = real.Count == 0 && zones.Count > 0;
            int boards = real.Count(z => !IsProcessor(z.Name)), n = 0;
            return real.Select(z => new TemperatureReading
            {
                Name = IsProcessor(z.Name) ? "Processor" : boards == 1 ? "Mainboard" : $"Mainboard sensor {++n}",
                Celsius = Math.Round(z.Celsius, 1),
            }).ToList();
        }

        private static bool IsProcessor(string zone) => zone.Contains("CPU", StringComparison.OrdinalIgnoreCase);

        internal bool IsReal(string zone, double celsius)
        {
            if (!firstSeen.TryAdd(zone, celsius) && Math.Abs(firstSeen[zone] - celsius) > 0.05) moved.Add(zone);
            return moved.Contains(zone) || !IsStockFigure(celsius);
        }

        /// <summary>A whole number of kelvin that firmware without a sensor is known to fill in: 290, 298, 300, 301 and 303.</summary>
        internal static bool IsStockFigure(double celsius) =>
            new[] { 16.85, 24.85, 26.85, 27.85, 29.85 }.Any(stock => Math.Abs(stock - celsius) < 0.03);

        public void Dispose() => counter.Dispose();
    }

    /// <summary>One Windows performance counter over all its instances. Empty when this machine does not have it.</summary>
    internal sealed class CounterArray(string path) : IDisposable
    {
        private const int MoreData = unchecked((int)0x800007D2), FormatDouble = 0x200, ItemSize = 24;
        private IntPtr query, counter;

        public bool Opened { get; private set; }

        /// <summary>The first counter a program opens costs over a second of processor time, so it waits until someone reads it.</summary>
        private void Open()
        {
            Opened = true;
            if (PdhOpenQueryW(null, IntPtr.Zero, out query) != 0) query = IntPtr.Zero;
            else if (PdhAddEnglishCounterW(query, path, IntPtr.Zero, out counter) != 0) counter = IntPtr.Zero;
        }

        public List<(string Name, double Value)> Read()
        {
            if (!Opened) Open();
            var result = new List<(string, double)>();
            if (counter == IntPtr.Zero || PdhCollectQueryData(query) != 0) return result;
            int size = 0;
            if (PdhGetFormattedCounterArrayW(counter, FormatDouble, ref size, out _, IntPtr.Zero) != MoreData || size <= 0) return result;
            IntPtr items = Marshal.AllocHGlobal(size);
            try
            {
                if (PdhGetFormattedCounterArrayW(counter, FormatDouble, ref size, out int count, items) != 0) return result;
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = items + i * ItemSize;
                    bool valid = Marshal.ReadInt32(item, 8) is 0 or 1;
                    if (valid) result.Add((Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "", BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16))));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(items);
            }
            return result;
        }

        public void Dispose()
        {
            if (query != IntPtr.Zero) PdhCloseQuery(query);
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern int PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
        [DllImport("pdh.dll")]
        private static extern int PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll")]
        private static extern int PdhGetFormattedCounterArrayW(IntPtr counter, int format, ref int size, out int count, IntPtr items);
        [DllImport("pdh.dll")]
        private static extern int PdhCloseQuery(IntPtr query);
    }
}
