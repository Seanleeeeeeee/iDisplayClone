using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace iDisplaySender
{
    /// <summary>MJPEG 编码器：兼容性最好，作为所有系统上的可靠备援。</summary>
    internal class MjpegEncoder : IFrameEncoder
    {
        private readonly ImageCodecInfo _codec;
        private readonly EncoderParameters _params;

        public string Name { get { return "MJPEG"; } }
        public byte FrameType { get { return Protocol.TypeMjpeg; } }

        public MjpegEncoder(int quality)
        {
            quality = Math.Max(10, Math.Min(100, quality));
            _codec = FindEncoder(ImageFormat.Jpeg);
            if (_codec == null) throw new InvalidOperationException("系统未安装 JPEG 编码器");
            _params = new EncoderParameters(1);
            _params.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
        }

        public bool Encode(Bitmap frame, out byte[] outData, out bool isKeyframe)
        {
            isKeyframe = true; // MJPEG 每帧都是独立关键帧
            try
            {
                using (MemoryStream ms = new MemoryStream())
                {
                    frame.Save(ms, _codec, _params);
                    outData = ms.ToArray();
                    return outData.Length > 0;
                }
            }
            catch
            {
                outData = null;
                return false;
            }
        }

        private static ImageCodecInfo FindEncoder(ImageFormat format)
        {
            foreach (ImageCodecInfo codec in ImageCodecInfo.GetImageEncoders())
                if (codec.FormatID == format.Guid) return codec;
            return null;
        }

        public void Dispose()
        {
            if (_params != null) _params.Dispose();
        }
    }
}
