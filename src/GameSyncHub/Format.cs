using System;
using GameSyncHub.Core;

namespace GameSyncHub
{
    public static class Format
    {
        public static string Bytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            double value = bytes;
            string[] units = { "KB", "MB", "GB", "TB" };
            int unit = -1;
            do
            {
                value /= 1024;
                unit++;
            }
            while (value >= 1024 && unit < units.Length - 1);
            return value.ToString(value >= 100 ? "0" : value >= 10 ? "0.0" : "0.00") + " " + units[unit];
        }

        public static string Percent(double value) => Math.Max(0, Math.Min(100, value)).ToString("0") + "%";

        public static string LinkName(LinkKind kind)
        {
            switch (kind)
            {
                case LinkKind.Wired: return "有线";
                case LinkKind.Usb: return "USB / Type-C";
                case LinkKind.Bluetooth: return "蓝牙";
                case LinkKind.Wifi: return "Wi-Fi";
                case LinkKind.Test: return "本机测试";
                case LinkKind.Other: return "其他网络";
                default: return "未连接";
            }
        }

        public static string ShortId(string deviceId) =>
            string.IsNullOrEmpty(deviceId) ? "" : deviceId.Length <= 7 ? deviceId : deviceId.Substring(0, 7);

        /// <summary>Rough transfer time at Bluetooth PAN speed; for guidance only.</summary>
        public static string BluetoothEstimate(long bytes)
        {
            double seconds = bytes / 100_000.0;
            if (seconds < 90) return Math.Max(1, Math.Round(seconds / 10) * 10) + " 秒";
            if (seconds < 5400) return Math.Round(seconds / 60) + " 分钟";
            return (seconds / 3600).ToString("0.#") + " 小时";
        }
    }
}
