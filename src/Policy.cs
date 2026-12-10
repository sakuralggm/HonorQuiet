using System;

namespace HonorQuiet {
    public sealed class Settings {
        public double QuietBelow = 45;
        public double AutoAbove = 55;
        public double MaxCpuPercent = 15;
        public double MaxGpuPercent = 15;
        public double MaxChargeWatts = 5;
        public int StableSeconds = 10;
        public decimal MaxQuietSeconds = 30;
        public decimal CooldownSeconds = 30;
        public void Validate() {
            if (!Finite(QuietBelow) || QuietBelow < 0 || QuietBelow > 100) throw new ArgumentException("进入低温停转温度请填写 0～100℃。");
            if (!Finite(AutoAbove) || AutoAbove < 0 || AutoAbove > 100) throw new ArgumentException("恢复默认风扇曲线温度请填写 0～100℃。");
            if (AutoAbove < QuietBelow + 3) {
                if (QuietBelow > 97) throw new ArgumentException("这组温度还不能应用：恢复温度最高为 100℃，还要比进入温度高至少 3℃。请把进入温度设为 97℃或以下。");
                throw new ArgumentException(string.Format("新参数没有应用：进入温度是 {0}℃，恢复默认风扇曲线的温度至少要设为 {1}℃。", QuietBelow, QuietBelow + 3));
            }
            if (!Finite(MaxCpuPercent) || MaxCpuPercent < 0 || MaxCpuPercent > 100) throw new ArgumentException("CPU 使用率上限请填写 0～100%。");
            if (!Finite(MaxGpuPercent) || MaxGpuPercent < 0 || MaxGpuPercent > 100) throw new ArgumentException("GPU 使用率上限请填写 0～100%。");
            if (!Finite(MaxChargeWatts) || MaxChargeWatts < 0 || MaxChargeWatts > 100) throw new ArgumentException("电池充电功率上限请填写 0～100W。");
            if (StableSeconds < 3 || StableSeconds > 120) throw new ArgumentException("停转前稳定等待时间请填写 3～120 秒。");
            if (MaxQuietSeconds < 0) throw new ArgumentException("单次停转最长时间不能是负数。填 0 表示不请求停转。");
            if (CooldownSeconds < 0) throw new ArgumentException("自动散热休息时间不能是负数。填 0 表示恢复默认曲线后不额外等待。");
        }
        static bool Finite(double n) { return !double.IsNaN(n) && !double.IsInfinity(n); }
    }
    public sealed class Sample {
        public double Temperature;
        public double CpuPercent;
        public double GpuPercent = -1;
        public bool GpuKnown;
        public double GpuAgeSeconds;
        public string GpuEngine;
        public string GpuError;
        public double ChargeWatts = -1;
        public bool ChargeRateKnown;
        public bool PowerOnline;
        public double TelemetryAgeSeconds;
        public bool Charging;
        public bool BatteryKnown;
        public int Fan0;
        public int Fan1;
        public int Curve;
        public bool Valid {
            get { return Temperature > 0 && Temperature <= 110 && !double.IsNaN(Temperature) && CpuPercent >= 0 && CpuPercent <= 100 && !double.IsNaN(CpuPercent) && Fan0 >= 0 && Fan0 <= 20000 && Fan1 >= 0 && Fan1 <= 20000 && BatteryKnown && GpuKnown && GpuPercent >= 0 && GpuPercent <= 100; }
        }
    }
    public sealed class Decision {
        public bool Quiet;
        public string Reason;
        public string LiveReason;
        public Decision(bool quiet, string reason, string liveReason = null) { Quiet = quiet; Reason = reason; LiveReason = liveReason ?? reason; }
    }
    public sealed class Policy {
        readonly Settings settings;
        double? belowSince, quietSince, lastTime, cooldownSince;
        bool quiet;
        public Policy(Settings value) { value.Validate(); settings = value; }
        public Decision Step(Sample s, double now) {
            if (lastTime.HasValue && now < lastTime.Value) {
                // Preserve elapsed user-configured timers across a clock reset.
                // A time discontinuity alone no longer restores the curve.
                double shift=now-lastTime.Value;
                if(belowSince.HasValue)belowSince+=shift;
                if(quietSince.HasValue)quietSince+=shift;
                if(cooldownSince.HasValue)cooldownSince+=shift;
            }
            lastTime = now;
            if (s == null) return Auto(now, "温度、CPU 使用率、风扇转速等数据缺失或不合理，无法可靠判断，使用默认风扇曲线", true);
            if (!s.GpuKnown) return Auto(now, "GPU 使用率读取失败，使用默认风扇曲线", true);
            if (!s.Valid) return Auto(now, "温度、CPU 使用率、风扇转速等数据缺失或不合理，无法可靠判断，使用默认风扇曲线", true);
            if (s.PowerOnline && (!s.ChargeRateKnown || double.IsNaN(s.ChargeWatts) || s.ChargeWatts < 0 || s.ChargeWatts > 200)) return Auto(now, "无法读到有效的电池充电功率，使用默认风扇曲线", false);
            if (s.PowerOnline && s.ChargeWatts > settings.MaxChargeWatts) return Auto(now, "电池充电功率超过设置的最高停转上限，使用默认风扇曲线", false);
            if (s.Temperature >= settings.AutoAbove) return Auto(now, "温度达到或超过“恢复默认风扇曲线”阈值，使用默认风扇曲线散热。", false);
            if (s.CpuPercent > settings.MaxCpuPercent) return Auto(now, "CPU 使用率超过设置的最高停转上限，使用默认风扇曲线", false);
            if (s.GpuPercent > settings.MaxGpuPercent) return Auto(now, "GPU 使用率超过设置的最高停转上限，使用默认风扇曲线", false);
            if (settings.MaxQuietSeconds == 0) return Auto(now, "最长停转时间为 0 秒：本策略不请求停转", false);
            if (quiet && now - quietSince.Value >= (double)settings.MaxQuietSeconds) return Auto(now, "停转已达到设置的最长时间，恢复默认风扇曲线", true);
            if (quiet) return new Decision(true, "已经进入模拟停转阶段，目前还没有触发恢复默认风扇曲线的条件。", "已发出停转请求，目前还没有触发恢复默认风扇曲线的条件。");
            if (cooldownSince.HasValue && now - cooldownSince.Value < (double)settings.CooldownSeconds) {
                belowSince = null;
                return new Decision(false, "自动散热休息中，暂时不允许再次进入停转");
            }
            cooldownSince = null;
            if (s.Temperature > settings.QuietBelow) { belowSince = null; return new Decision(false, "温度高于设置的“进入低温停转”阈值，暂不满足停转条件。"); }
            if (!belowSince.HasValue) belowSince = now;
            if (now - belowSince.Value < settings.StableSeconds) return new Decision(false, "各项条件暂时满足，但还没连续保持满“稳定等待”的秒数。");
            quiet = true; quietSince = now; belowSince = null;
            return new Decision(true, "温度、CPU、GPU 与充电功率条件均满足，开始请求停转");
        }
        Decision Auto(double now, string why, bool cooldown) {
            if (quiet || cooldown) cooldownSince = now;
            quiet = false; quietSince = null; belowSince = null;
            return new Decision(false, why);
        }
    }
}
