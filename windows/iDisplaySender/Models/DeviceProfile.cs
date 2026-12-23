using System;
using System.Text.RegularExpressions;

namespace iDisplaySender
{
    /// <summary>
    /// 根据接收端上报的硬件信息（hw.model / CPU 核心 / 内存 / 屏幕像素 / 系统版本）
    /// 评估解码与显示能力，为每台 iPad/iPhone 选择清晰度优先的初始参数与自适应下限。
    /// </summary>
    internal class DeviceProfile
    {
        public string Tier;
        public int MaxWidth;
        public int MaxHeight;
        public int MaxFps;
        public double BitsPerPixel;
        public int MinMjpegQuality;
        public double MinResolutionScale;
        public int MaxBitrateKbps;

        private static readonly DeviceProfile High = new DeviceProfile
        {
            Tier = "高配", MaxWidth = 2560, MaxHeight = 1920, MaxFps = 60,
            BitsPerPixel = 0.14, MinMjpegQuality = 82, MinResolutionScale = 0.80, MaxBitrateKbps = 12000
        };
        private static readonly DeviceProfile Mid = new DeviceProfile
        {
            Tier = "中配", MaxWidth = 1920, MaxHeight = 1440, MaxFps = 30,
            BitsPerPixel = 0.12, MinMjpegQuality = 78, MinResolutionScale = 0.75, MaxBitrateKbps = 8000
        };
        private static readonly DeviceProfile Low = new DeviceProfile
        {
            Tier = "基础", MaxWidth = 1280, MaxHeight = 960, MaxFps = 24,
            BitsPerPixel = 0.10, MinMjpegQuality = 72, MinResolutionScale = 0.70, MaxBitrateKbps = 4500
        };

        public static DeviceProfile FromHello(ControlMessage msg)
        {
            if (msg == null) return Mid;
            string model = msg.Model ?? "";
            int cores = msg.Cores ?? 0;
            long mem = msg.Mem ?? 0;
            long pixels = (long)(msg.ScreenW ?? 0) * (msg.ScreenH ?? 0);
            int iosMajor = 0;
            string os = msg.Os ?? "";
            Match om = Regex.Match(os, @"(\d+)\.");
            if (om.Success) int.TryParse(om.Groups[1].Value, out iosMajor);

            // 优先按 Apple 硬件型号代数判定（hw.model 如 iPad7,5 / iPhone12,1）
            Match m = Regex.Match(model, @"^(iPad|iPhone)(\d+),", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                bool ipad = m.Groups[1].Value.Equals("iPad", StringComparison.OrdinalIgnoreCase);
                int gen;
                if (int.TryParse(m.Groups[2].Value, out gen))
                {
                    if (ipad)
                    {
                        if (gen >= 11) return High;   // iPad Air 3+ / iPad 9+ / iPad mini 5+ / M 系列
                        if (gen >= 7) return Mid;     // iPad 7/8 / iPad Pro 2 (A10/A10X)
                        return Low;                   // iPad 5/6 及更早 (A8/A9)
                    }
                    if (gen >= 13) return High;
                    if (gen >= 10) return Mid;
                    return Low;
                }
            }

            // 没有型号时按屏幕像素 + 核心数 + 内存推断
            if (pixels >= 2048L * 1536 && (cores >= 6 || mem >= 3L * 1024 * 1024 * 1024)) return High;
            if (pixels >= 1024L * 768 && (cores >= 4 || iosMajor >= 13)) return Mid;
            return Low;
        }

        /// <summary>按清晰度优先的每像素比特数估算码率，保证文字/线条不糊。</summary>
        public int RecommendBitrateKbps(int width, int height, int fps)
        {
            double bps = (double)width * height * Math.Max(1, fps) * BitsPerPixel;
            int kbps = (int)Math.Round(bps / 1000.0);
            if (kbps < 1800) kbps = 1800;
            if (kbps > MaxBitrateKbps) kbps = MaxBitrateKbps;
            return kbps;
        }

        public override string ToString()
        {
            return Tier + " (≤" + MaxWidth + "x" + MaxHeight + " @" + MaxFps + "fps)";
        }
    }
}
