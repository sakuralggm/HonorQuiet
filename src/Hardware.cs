using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace HonorQuiet {
    public sealed class Identity {
        public string Model, Board, Bios, DsdtHash, WmiHash, StableDsdtHash, StableWmiHash;
    }
    public interface IHardware : IDisposable {
        Identity Id { get; }
        int Curve();
        void SetCurve(int curve);
        Sample Read();
    }
    public sealed class Hardware : IHardware {
        ManagementObject instance;
        ulong oldIdle, oldKernel, oldUser;
        bool haveCpu;
        readonly GpuSampler gpu = new GpuSampler();
        public Identity Id { get; private set; }
        public Hardware() {
            Id = Inspect();
            AssertReviewed(Id);
            using (var search = new ManagementObjectSearcher("root\\wmi", "SELECT * FROM OemWMIMethod")) {
                search.Options.Timeout = TimeSpan.FromSeconds(3);
                foreach (ManagementObject item in search.Get()) {
                    if (Convert.ToString(item["InstanceName"]) == @"ACPI\PNP0C14\HWMI_0" && Convert.ToBoolean(item["Active"])) {
                        if (instance != null) { item.Dispose(); throw new InvalidOperationException("发现重复的硬件接口。"); }
                        instance = item;
                    } else item.Dispose();
                }
            }
            if (instance == null) throw new InvalidOperationException("未找到已审阅的 HWMI_0 接口。请确认以管理员运行。");
            Cpu();
        }
        static string Property(string query, string field) {
            using (var s = new ManagementObjectSearcher(query))
            using (var items = s.Get()) {
                foreach (ManagementObject item in items) using (item) return Convert.ToString(item[field]).Trim();
            }
            throw new InvalidOperationException("硬件信息不可用：" + field);
        }
        public static Identity Inspect() {
            if (Property("SELECT Manufacturer FROM Win32_ComputerSystem", "Manufacturer") != "HONOR") throw new InvalidOperationException("仅适用于 HONOR。");
            var id = new Identity {
                Model = Property("SELECT Model FROM Win32_ComputerSystem", "Model"),
                Board = Property("SELECT Version FROM Win32_BaseBoard", "Version"),
                Bios = Property("SELECT SMBIOSBIOSVersion FROM Win32_BIOS", "SMBIOSBIOSVersion")
            };
            using (var root = Registry.LocalMachine.OpenSubKey(@"HARDWARE\ACPI", false)) {
                if (root == null) throw new InvalidOperationException("ACPI 缓存不可用。");
                foreach (var name in root.GetSubKeyNames()) if (name == "DSDT" || name.StartsWith("SSD", StringComparison.Ordinal))
                    using (var key = root.OpenSubKey(name, false)) FindTables(key, id);
            }
            return id;
        }
        static void FindTables(RegistryKey key, Identity id) {
            if (key == null) return;
            foreach (var name in key.GetValueNames()) {
                var raw = key.GetValue(name) as byte[];
                if (raw == null || raw.Length < 36) continue;
                string sig = System.Text.Encoding.ASCII.GetString(raw, 0, 4);
                string oem = System.Text.Encoding.ASCII.GetString(raw, 16, 8).Trim('\0', ' ');
                if (sig != "DSDT" && !(sig == "SSDT" && oem == "WmiTable")) continue;
                if (BitConverter.ToUInt32(raw, 4) != raw.Length) throw new InvalidOperationException("固件长度校验失败。");
                int sum = 0; foreach (byte b in raw) sum = (sum + b) & 255;
                if (sum != 0) throw new InvalidOperationException("固件校验和失败。");
                string hash; using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(raw)).Replace("-", "").ToLowerInvariant();
                if (sig == "DSDT") {
                    if (id.DsdtHash != null && id.DsdtHash != hash) throw new InvalidOperationException("多份不同的 DSDT。");
                    id.DsdtHash = hash;
                    id.StableDsdtHash = StableHash(raw, false);
                } else {
                    if (id.WmiHash != null && id.WmiHash != hash) throw new InvalidOperationException("多份不同的 WmiTable。");
                    id.WmiHash = hash;
                    id.StableWmiHash = StableHash(raw, true);
                }
            }
            foreach (var child in key.GetSubKeyNames()) using (var sub = key.OpenSubKey(child, false)) FindTables(sub, id);
        }
        public static void AssertReviewed(Identity id) {
            if (id.Model != "ZQC-P" || id.Board != "M1050" || id.Bios != "1.12") throw new InvalidOperationException("仅支持已审阅的 ZQC-P / M1050 / BIOS 1.12。");
            bool exact = id.DsdtHash == "cde752fbd0919356dbba6a766fb0b4295dc79c3681a9d9f231896cd4ce5fb08f" && id.WmiHash == "6ee35cc8950713d91b6637699bdecb402134dafbd250b09169ba8a6efa447c9f";
            bool normalized = id.StableDsdtHash == "1894266e27b6e488cbe8a40d117d8b9da86327a9170efdffb417a4238adcbd08" && id.StableWmiHash == "e35335b19a83818a3e73a0217e0b459be1b4a26142eb3376c9ad9f324db7c95c";
            if (!exact && !normalized) throw new InvalidOperationException("固件代码或布局校验值变化，拒绝硬件调用。需重新审阅，不能跳过保护。");
        }
        public static string StableHash(byte[] source, bool wmi) {
            if (source.Length != (wmi ? 5081 : 246912)) throw new InvalidOperationException("固件表布局与审阅版本不同。");
            byte[] raw = (byte[])source.Clone(); raw[9] = 0; // Header checksum changes with boot-time addresses.
            if (wmi) MaskAddress(raw, 1042, "HNVS", true);
            else {
                MaskAddress(raw,28510,"TCNB",false); MaskAddress(raw,28528,"IPNB",false);
                MaskAddress(raw,28564,"IGNB",false); MaskAddress(raw,28582,"HBNB",false);
                MaskAddress(raw,28600,"VMNB",false); MaskAddress(raw,28618,"TSNB",false);
                MaskAddress(raw,56118,"PNVB",false); MaskAddress(raw,53468,"GNVS",true);
                MaskAddress(raw,64630,"OGNS",true); MaskAddress(raw,64732,"MDBG",true);
            }
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(raw)).Replace("-", "").ToLowerInvariant();
        }
        static void MaskAddress(byte[] raw, int position, string name, bool region) {
            if (System.Text.Encoding.ASCII.GetString(raw, position, 4) != name) throw new InvalidOperationException("固件地址字段位置变化。");
            int value;
            if (region) {
                if (raw[position-2] != 0x5B || raw[position-1] != 0x80 || raw[position+4] != 0 || raw[position+5] != 0x0C) throw new InvalidOperationException("固件区域声明变化。");
                value = position + 6;
            } else {
                if (raw[position-1] != 0x08 || raw[position+4] != 0x0C) throw new InvalidOperationException("固件地址声明变化。");
                value = position + 5;
            }
            Array.Clear(raw, value, 4);
        }
        public static bool IsPresetCurve(int curve) { return curve>=0xA1 && curve<=0xA9; }
        // All allowed commands are specified here; callers cannot supply raw opcodes.
        public static byte[] Request(string query, int arg) {
            byte[] bytes = new byte[64];
            switch (query) {
                case "Temperature": if (arg != 0) throw new ArgumentException(); bytes[0] = 2; bytes[1] = 2; break;
                case "Fan": if (arg < 0 || arg > 1) throw new ArgumentException(); bytes[0] = 2; bytes[1] = 8; bytes[2] = (byte)arg; break;
                case "Curve": if (arg != 0) throw new ArgumentException(); bytes[0] = 7; bytes[1] = 11; break;
                case "SetCurve": if (arg != 0xA0 && arg != 0xAC && !IsPresetCurve(arg)) throw new ArgumentException("仅允许默认 A0、预设 A1～A9 和停转请求 AC。"); bytes[0] = 7; bytes[1] = 8; bytes[2] = (byte)arg; break;
                default: throw new ArgumentException("未知硬件请求。");
            }
            return bytes;
        }
        byte[] Call(string query, int arg) {
            using (var input = instance.GetMethodParameters("OemWMIfun")) {
                input["u8Input"] = Request(query, arg);
                using (var result = instance.InvokeMethod("OemWMIfun", input, new InvokeMethodOptions { Timeout = TimeSpan.FromSeconds(3) })) {
                    // System.Management may omit the ReturnValue property that
                    // Invoke-CimMethod synthesizes. The firmware status byte is
                    // authoritative; an explicitly returned false still fails.
                    object returned = null; byte[] raw = null;
                    foreach (PropertyData p in result.Properties) {
                        if (p.Name.Equals("ReturnValue", StringComparison.OrdinalIgnoreCase)) returned = p.Value;
                        if (p.Name.Equals("u8Output", StringComparison.OrdinalIgnoreCase)) raw = p.Value as byte[];
                    }
                    if ((returned != null && !Convert.ToBoolean(returned)) || raw == null || raw.Length < 4 || raw[0] != 0)
                        throw new InvalidOperationException("固件请求失败：" + query);
                    return raw;
                }
            }
        }
        public int Curve() { return Call("Curve", 0)[1]; }
        public void SetCurve(int curve) {
            Call("SetCurve", curve);
            if (Curve() != curve) throw new InvalidOperationException("曲线写入后的回读不一致。");
        }
        public Sample Read() {
            var elapsed = Stopwatch.StartNew();
            byte[] t = Call("Temperature", 0), a = Call("Fan", 0), b = Call("Fan", 1);
            var s = new Sample { Temperature = t[1] == 0 ? t[2] : -1, Fan0 = a[1] + 256 * a[2], Fan1 = b[1] + 256 * b[2], Curve = Curve(), CpuPercent = Cpu() };
            using (var search = new ManagementObjectSearcher("root\\wmi", "SELECT Charging, PowerOnline, ChargeRate FROM BatteryStatus")) {
                search.Options.Timeout = TimeSpan.FromSeconds(3);
                bool allRates = true; double watts = 0; int batteries = 0;
                foreach (ManagementObject item in search.Get()) using (item) {
                    if (item["Charging"] == null || item["PowerOnline"] == null) continue;
                    s.Charging |= Convert.ToBoolean(item["Charging"]); s.BatteryKnown = true;
                    s.PowerOnline |= Convert.ToBoolean(item["PowerOnline"]); batteries++;
                    if (item["ChargeRate"] == null) allRates = false;
                    else {
                        ulong rate = Convert.ToUInt64(item["ChargeRate"]);
                        if (rate >= 0x80000000 || rate > 200000) allRates = false;
                        else watts += rate / 1000.0;
                    }
                }
                s.ChargeRateKnown = batteries > 0 && allRates;
                s.ChargeWatts = s.ChargeRateKnown ? watts : -1;
            }
            var graphics = gpu.Read();
            s.GpuKnown = graphics.Known; s.GpuPercent = graphics.Percent; s.GpuAgeSeconds = graphics.AgeSeconds;
            s.GpuEngine = graphics.BusiestEngine; s.GpuError = graphics.Error;
            s.TelemetryAgeSeconds = elapsed.Elapsed.TotalSeconds;
            return s;
        }
        [StructLayout(LayoutKind.Sequential)] struct Times { public uint Low, High; public ulong Value { get { return ((ulong)High << 32) | Low; } } }
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetSystemTimes(out Times idle, out Times kernel, out Times user);
        double Cpu() {
            Times idle, kernel, user;
            if (!GetSystemTimes(out idle, out kernel, out user)) throw new InvalidOperationException("CPU 负载读取失败。");
            double result = -1;
            if (haveCpu) {
                ulong total = (kernel.Value - oldKernel) + (user.Value - oldUser), free = idle.Value - oldIdle;
                if (total > 0 && free <= total) result = 100.0 * (total - free) / total;
            }
            oldIdle = idle.Value; oldKernel = kernel.Value; oldUser = user.Value; haveCpu = true;
            return result;
        }
        public void Dispose() { gpu.Dispose(); if (instance != null) instance.Dispose(); }
    }
}
