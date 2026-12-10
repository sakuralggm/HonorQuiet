using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace HonorQuiet {
    public sealed class GpuCounter {
        public string Name;
        public double Percent;
        public uint Status;
    }
    public sealed class GpuReading {
        public bool Known;
        public double Percent = -1;
        public double AgeSeconds;
        public string BusiestEngine;
        public string Error;
    }
    public sealed class GpuTimestampTracker {
        long? previous;
        double advancedAt;
        public double Age(long timestamp, double monotonicNow) {
            if (timestamp <= 0) throw new InvalidOperationException("GPU 计数器时间戳无效");
            if (!previous.HasValue || timestamp != previous.Value || monotonicNow<advancedAt) { advancedAt = monotonicNow; previous = timestamp; }
            return monotonicNow - advancedAt;
        }
    }
    public static class GpuAggregation {
        static readonly Regex Name = new Regex(@"^pid_\d+_(luid_0x[0-9a-f]+_0x[0-9a-f]+_phys_\d+_eng_\d+)_engtype_(.*?)(?:#\d+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        public static GpuReading Aggregate(IEnumerable<GpuCounter> counters, double age) {
            var result = new GpuReading { AgeSeconds = age };
            if (double.IsNaN(age) || double.IsInfinity(age) || age < -1) { result.Error = "GPU 数据时间无效"; return result; }
            var engines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in counters) {
                if (c == null || c.Name == null) continue;
                var m = Name.Match(c.Name); if (!m.Success) continue;
                if (c.Status == 0x800007D1) continue; // Exited process / missing instance.
                if ((c.Status != 0 && c.Status != 1) || double.IsNaN(c.Percent) || double.IsInfinity(c.Percent) || c.Percent < 0) { result.Error = "GPU 计数器数据无效"; return result; }
                string key = m.Groups[1].Value;
                double total; engines.TryGetValue(key, out total); engines[key] = total + c.Percent;
            }
            if (engines.Count == 0) { result.Error = "没有有效 GPU 引擎数据"; return result; }
            result.Known = true; result.Percent = 0;
            double largest = -1;
            foreach (var e in engines) if (e.Value > largest) { largest = e.Value; result.Percent = Math.Min(100, e.Value); result.BusiestEngine = e.Key; }
            return result;
        }
    }
    // A persistent PDH query avoids running a slow WMI performance-class query
    // every sample. The English counter path also works on Chinese Windows.
    public sealed class GpuSampler : IDisposable {
        IntPtr query, counter;
        readonly Stopwatch warmup = Stopwatch.StartNew();
        readonly GpuTimestampTracker freshness = new GpuTimestampTracker();
        string initializationError;
        const uint DoubleFormat = 0x200, MoreData = 0x800007D2;
        [StructLayout(LayoutKind.Sequential)] struct Value { public uint Status; public double Number; }
        [StructLayout(LayoutKind.Sequential)] struct Item { public IntPtr Name; public Value Value; }
        [DllImport("pdh.dll", CharSet=CharSet.Unicode)] static extern uint PdhOpenQueryW(string source, IntPtr user, out IntPtr query);
        [DllImport("pdh.dll", CharSet=CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
        [DllImport("pdh.dll")] static extern uint PdhCollectQueryDataWithTime(IntPtr query, out long timestamp);
        [DllImport("pdh.dll", CharSet=CharSet.Unicode)] static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bytes, out uint count, IntPtr buffer);
        [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);
        static void Require(uint code, string name) { if (code != 0) throw new InvalidOperationException(name + ": 0x" + code.ToString("X8")); }
        public GpuSampler() {
            try {
                Require(PdhOpenQueryW(null, IntPtr.Zero, out query), "GPU query");
                Require(PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out counter), "GPU counter");
                long stamp; Require(PdhCollectQueryDataWithTime(query, out stamp), "GPU warmup");
                freshness.Age(stamp, warmup.Elapsed.TotalSeconds);
            } catch (Exception ex) { initializationError = ex.Message; }
        }
        public GpuReading Read() {
            try {
                if (initializationError != null) throw new InvalidOperationException(initializationError);
                if (warmup.Elapsed.TotalSeconds < 0.5) return new GpuReading { Error = "GPU 计数器预热中" };
                long stamp; Require(PdhCollectQueryDataWithTime(query, out stamp), "GPU collect");
                // Compare progression within the PDH clock, then use a monotonic
                // timer for age. Do not mix provider FILETIME and wall-clock zones.
                double age = freshness.Age(stamp, warmup.Elapsed.TotalSeconds);
                uint size = 0, count;
                uint code = PdhGetFormattedCounterArrayW(counter, DoubleFormat, ref size, out count, IntPtr.Zero);
                if (code != MoreData || size == 0) throw new InvalidOperationException("GPU array unavailable: 0x" + code.ToString("X8"));
                IntPtr buffer = Marshal.AllocHGlobal(checked((int)size));
                try {
                    Require(PdhGetFormattedCounterArrayW(counter, DoubleFormat, ref size, out count, buffer), "GPU values");
                    var values = new List<GpuCounter>(); int stride = Marshal.SizeOf(typeof(Item));
                    if ((long)count * stride > size) throw new InvalidOperationException("GPU counter array size mismatch");
                    for (int i = 0; i < count; i++) {
                        var item = (Item)Marshal.PtrToStructure(IntPtr.Add(buffer, i * stride), typeof(Item));
                        values.Add(new GpuCounter { Name = Marshal.PtrToStringUni(item.Name), Percent = item.Value.Number, Status = item.Value.Status });
                    }
                    return GpuAggregation.Aggregate(values, age);
                } finally { Marshal.FreeHGlobal(buffer); }
            } catch (Exception ex) { return new GpuReading { Error = ex.Message }; }
        }
        public void Dispose() { if (query != IntPtr.Zero) { PdhCloseQuery(query); query = IntPtr.Zero; } }
    }
}
