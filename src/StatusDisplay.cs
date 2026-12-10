using System;

namespace HonorQuiet {
    public sealed class StatusView {
        public string Headline;
        public string ModeLine;
        public bool Fresh;
        public bool Attention;
    }
    public static class StatusDisplay {
        public static StatusView Build(Status status, bool connected, bool fresh, bool recoveryPending = false) {
            if(status!=null && (status.Reconnecting || status.ReadingError!=null)) return new StatusView {
                Headline=recoveryPending ? "恢复默认曲线尚未确认，传感器正在重连" : "传感器读取暂时失败，正在自动重连",
                ModeLine="尚无新的有效读数；不会把旧读数当成当前状态，也不会自动重新启用控制。",
                Attention=true,Fresh=false
            };
            if (status != null && status.Mode == "已停止") connected = false;
            if (!connected || !fresh || status == null || status.Sample == null) return new StatusView {
                Headline = recoveryPending ? "恢复默认风扇曲线尚未确认" : !connected ? "实时读取已停止，当前风扇状态未知" : "正在等待新的传感器读数",
                ModeLine = recoveryPending ? "请查看恢复结果；不要把上次读数当成当前状态。" : "旧读数仅供参考。重新读取后，状态会自动刷新。",
                Attention = recoveryPending, Fresh = false
            };
            var sample = status.Sample;
            bool validRpm = sample.Fan0 >= 0 && sample.Fan0 <= 20000 && sample.Fan1 >= 0 && sample.Fan1 <= 20000;
            string fans = !validRpm ? "转速数据无效" : sample.Fan0 == 0 && sample.Fan1 == 0 ? "停转（两个转速均为 0）" : "正在转动";
            string curve = sample.Curve == 0xA0 ? "默认风扇曲线 A0" : Hardware.IsPresetCurve(sample.Curve) ? "预设曲线 A"+(sample.Curve-0xA0) : sample.Curve == 0xAC ? "停转请求曲线" : "其他曲线 0x" + sample.Curve.ToString("X2");
            string mode;
            if (status.Mode == "预设曲线") mode = "模式：手动选择预设曲线  |  不使用上方停转策略参数；转速以实时读数为准";
            else if (status.Mode == "手动停转") mode = "模式：手动停转，忽略策略条件  |  请用恢复按钮结束（实际效果看转速读数）";
            else if (status.Mode == "实验控制") mode = "模式：正在实行策略  |  目标：" + (status.WouldQuiet ? "请求停转" : "使用默认风扇曲线") + "（实际效果看转速读数）";
            else if (status.Mode == "只读策略模拟") mode = "模式：策略模拟  |  判断：" + (status.WouldQuiet ? "可以请求停转" : "使用默认风扇曲线") + "（不控制真实风扇）";
            else mode = "模式：只读观察（不控制风扇）";
            return new StatusView {
                Headline = "当前曲线：" + curve + "  |  实际风扇：" + fans,
                ModeLine = mode, Fresh = true,
                Attention = !validRpm || (sample.Curve == 0xAC && (sample.Fan0 != 0 || sample.Fan1 != 0))
            };
        }
    }
}
