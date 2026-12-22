using System;
using System.Drawing;

namespace iDisplaySender
{
    /// <summary>视频帧编码器抽象。Encode 成功返回 true，outData 为编码后负载。</summary>
    internal interface IFrameEncoder : IDisposable
    {
        string Name { get; }
        byte FrameType { get; }
        bool Encode(Bitmap frame, out byte[] outData, out bool isKeyframe);
    }
}
