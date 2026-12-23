using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using iDisplaySender.Media;

namespace iDisplaySender
{
    /// <summary>
    /// 基于 Media Foundation H.264 Encoder MFT 的硬件/软件编码器。
    /// 输入 RGB32 位图 -> NV12 -> H.264 Annex-B（带 SPS/PPS，VideoToolbox 可直接解码）。
    /// 若本机不可用（无 MF / 无编码器），构造抛异常，由上层自动回退 MJPEG。
    /// </summary>
    internal class H264Encoder : IFrameEncoder
    {
        private IMFTransform _mft;
        private IMFMediaType _inType;
        private IMFMediaType _outType;
        private uint _outBufferSize;
        private int _width, _height, _fps, _bitrate;
        private long _frameIndex;
        private bool _coInited;
        private static readonly object InitLock = new object();
        private static bool _globalMfStarted;

        public string Name { get { return "H.264"; } }
        public byte FrameType { get { return Protocol.TypeH264; } }

        public H264Encoder(int width, int height, int fps, int bitrateKbps)
        {
            _width = width; _height = height; _fps = fps; _bitrate = bitrateKbps * 1000;
            // H.264 编码器要求宽高为偶数
            _width -= _width % 2; _height -= _height % 2;
            Initialize();
        }

        private void Check(int hr, string step)
        {
            if (hr < 0) throw new InvalidOperationException(step + " 失败, HRESULT=0x" + hr.ToString("X8"));
        }

        private void Initialize()
        {
            lock (InitLock)
            {
                int hr = MF.CoInitializeEx(IntPtr.Zero, 2); // COINIT_APARTMENTTHREADED
                if (hr == 0 || hr == 1) _coInited = true;   // S_OK / S_FALSE(已初始化)

                if (!_globalMfStarted)
                {
                    hr = MF.MFStartup(MF.MF_VERSION, 0);
                    if (hr == 0 || hr == MF.MF_E_MULTIPLE_STARTUPS)
                    {
                        _globalMfStarted = true;
                    }
                    else throw new InvalidOperationException("MFStartup 失败 0x" + hr.ToString("X8"));
                }
            }

            Guid clsid = MF.CLSID_CMSH264EncoderMFT;
            Guid iid = MF.IID_IMFTransform;
            IntPtr pUnk;
            Check(MF.CoCreateInstance(ref clsid, IntPtr.Zero, MF.CLSCTX_INPROC_SERVER, ref iid, out pUnk), "创建 H.264 编码器");
            _mft = (IMFTransform)Marshal.GetObjectForIUnknown(pUnk);
            Marshal.Release(pUnk);

            // 输出类型（H.264）
            Check(MF.MFCreateMediaType(out _outType), "创建输出媒体类型");
            Guid video = MF.MFMediaType_Video, h264 = MF.MFVideoFormat_H264;
            Check(_outType.SetGUID(ref MF.MF_MT_MAJOR_TYPE, ref video), "设置主类型");
            Check(_outType.SetGUID(ref MF.MF_MT_SUBTYPE, ref h264), "设置 H264 子类型");
            ulong frameSize = ((ulong)(uint)_width << 32) | (uint)_height;
            ulong frameRate = ((ulong)(uint)_fps << 32) | 1UL;
            Check(_outType.SetUINT64(ref MF.MF_MT_FRAME_SIZE, frameSize), "设置帧尺寸");
            Check(_outType.SetUINT64(ref MF.MF_MT_FRAME_RATE, frameRate), "设置帧率");
            Check(_outType.SetUINT32(ref MF.MF_MT_AVG_BITRATE, (uint)_bitrate), "设置码率");
            Check(_outType.SetUINT32(ref MF.MF_MT_INTERLACE_MODE, 2), "设置逐行扫描");
            // Baseline Profile ID = 66，兼容 iOS 8 VideoToolbox 硬解
            Guid mp2Profile = MF.MF_MT_MPEG2_PROFILE;
            _outType.SetUINT32(ref mp2Profile, 66);
            Guid sarKey = MF.MF_MT_PIXEL_ASPECT_RATIO;
            _outType.SetUINT64(ref sarKey, (1UL << 32) | 1UL); // 1:1 方形像素，避免比例拉伸
            Check(_mft.SetOutputType(0, _outType, 0), "协商输出类型");

            // 输入类型：优先 NV12，回退 IYUV/I420
            if (!TrySetInputType(MF.MFVideoFormat_NV12))
                if (!TrySetInputType(new Guid("56555949-0000-0010-8000-00AA00389B71"))) // IYUV
                    throw new InvalidOperationException("编码器不支持 NV12/IYUV 输入");

            // 记录输出缓冲区大小；每帧必须创建全新的 IMFSample/IMFMediaBuffer，
            // 复用 sample 会导致 ConvertToContiguousBuffer 后 MFT 输出状态损坏、几秒后停止产出帧。
            MFT_OUTPUT_STREAM_INFO info;
            Check(_mft.GetOutputStreamInfo(0, out info), "获取输出流信息");
            _outBufferSize = info.cbSize > 0 ? info.cbSize : (uint)(_width * _height * 3);
        }

        private bool TrySetInputType(Guid subtype)
        {
            for (uint i = 0; i < 32; i++)
            {
                IMFMediaType t;
                int hr = _mft.GetInputAvailableType(0, i, out t);
                if (hr < 0) break;
                Guid g;
                Guid subKey = MF.MF_MT_SUBTYPE;
                if (t.GetGUID(ref subKey, out g) == 0 && g == subtype)
                {
                    Guid video = MF.MFMediaType_Video;
                    t.SetGUID(ref MF.MF_MT_MAJOR_TYPE, ref video);
                    ulong frameSize = ((ulong)(uint)_width << 32) | (uint)_height;
                    ulong frameRate = ((ulong)(uint)_fps << 32) | 1UL;
                    t.SetUINT64(ref MF.MF_MT_FRAME_SIZE, frameSize);
                    t.SetUINT64(ref MF.MF_MT_FRAME_RATE, frameRate);
                    t.SetUINT32(ref MF.MF_MT_INTERLACE_MODE, 2);
                    int r = _mft.SetInputType(0, t, 0);
                    _inType = t;
                    return r == 0;
                }
                Marshal.ReleaseComObject(t);
            }
            return false;
        }

        public bool Encode(Bitmap frame, out byte[] outData, out bool isKeyframe)
        {
            outData = null; isKeyframe = false;
            try
            {
                byte[] nv12 = RgbToNv12(frame);
                IMFMediaBuffer inBuf;
                Check(MF.MFCreateMemoryBuffer((uint)nv12.Length, out inBuf), "创建输入 buffer");
                IntPtr ptr; uint max, cur;
                Check(inBuf.Lock(out ptr, out max, out cur), "锁定输入 buffer");
                Marshal.Copy(nv12, 0, ptr, nv12.Length);
                inBuf.SetCurrentLength((uint)nv12.Length);
                inBuf.Unlock();

                IMFSample inSample;
                Check(MF.MFCreateSample(out inSample), "创建输入 sample");
                inSample.AddBuffer(inBuf);
                Marshal.ReleaseComObject(inBuf);
                long duration = 10000000L / _fps;
                inSample.SetSampleTime(_frameIndex * duration);
                inSample.SetSampleDuration(duration);

                int hr = _mft.ProcessInput(0, inSample, 0);
                Marshal.ReleaseComObject(inSample);
                if (hr < 0) return false;

                // 每帧新建输出 sample + buffer，并在 finally 中完整释放，避免复用导致编码停帧
                IMFSample outSample = null;
                IntPtr outSamplePtr = IntPtr.Zero;
                MFT_OUTPUT_DATA_BUFFER[] outputs = new MFT_OUTPUT_DATA_BUFFER[1];
                try
                {
                    Check(MF.MFCreateSample(out outSample), "创建输出 sample");
                    IMFMediaBuffer outBuf;
                    Check(MF.MFCreateMemoryBuffer(_outBufferSize, out outBuf), "创建输出 buffer");
                    int addHr = outSample.AddBuffer(outBuf);
                    Marshal.ReleaseComObject(outBuf);
                    Check(addHr, "附加输出 buffer");

                    outputs[0].dwStreamID = 0;
                    outSamplePtr = Marshal.GetIUnknownForObject(outSample);
                    outputs[0].pSample = outSamplePtr;
                    uint status;
                    hr = _mft.ProcessOutput(0, 1, outputs, out status);
                    if (hr == MF.MF_E_TRANSFORM_NEED_MORE_INPUT) return false;
                    if (hr < 0) return false;

                    // MFT 可能替换 pSample，以实际返回的 sample 为准
                    IntPtr activePtr = outputs[0].pSample != IntPtr.Zero ? outputs[0].pSample : outSamplePtr;
                    IMFSample activeSample = activePtr == outSamplePtr
                        ? outSample : (IMFSample)Marshal.GetObjectForIUnknown(activePtr);
                    try
                    {
                        IMFMediaBuffer encBuf;
                        Check(activeSample.ConvertToContiguousBuffer(out encBuf), "读取编码 buffer");
                        IntPtr ep; uint emax, ecur;
                        encBuf.Lock(out ep, out emax, out ecur);
                        try
                        {
                            outData = new byte[ecur];
                            Marshal.Copy(ep, outData, 0, (int)ecur);
                        }
                        finally { encBuf.Unlock(); }
                        Marshal.ReleaseComObject(encBuf);
                    }
                    finally
                    {
                        if (!object.ReferenceEquals(activeSample, outSample))
                            Marshal.ReleaseComObject(activeSample);
                    }

                    isKeyframe = Protocol.IsH264Keyframe(outData, outData.Length);
                    _frameIndex++;
                    return outData.Length > 0;
                }
                finally
                {
                    if (outputs[0].pSample != IntPtr.Zero && outputs[0].pSample != outSamplePtr)
                        Marshal.Release(outputs[0].pSample);
                    if (outSamplePtr != IntPtr.Zero) Marshal.Release(outSamplePtr);
                    if (outSample != null) Marshal.ReleaseComObject(outSample);
                }
            }
            catch
            {
                outData = null;
                return false;
            }
        }

        /// <summary>32bpp BGR 位图转 NV12（BT.601）。指针直写，避免整帧拷贝与托管数组边界检查。</summary>
        private static unsafe byte[] RgbToNv12(Bitmap bmp)
        {
            int w = bmp.Width - bmp.Width % 2;
            int h = bmp.Height - bmp.Height % 2;
            byte[] nv12 = new byte[w * h * 3 / 2];
            Rectangle rect = new Rectangle(0, 0, w, h);
            BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                byte* src = (byte*)data.Scan0;
                int stride = data.Stride;
                fixed (byte* dst = nv12)
                {
                    byte* uvPlane = dst + w * h;
                    for (int y = 0; y < h; y += 2)
                    {
                        byte* row0 = src + y * stride;
                        byte* row1 = row0 + stride;
                        byte* y0 = dst + y * w;
                        byte* y1 = y0 + w;
                        byte* uv = uvPlane + (y >> 1) * w;
                        for (int x = 0; x < w; x += 2)
                        {
                            byte* p0 = row0 + x * 4;
                            byte* p1 = row1 + x * 4;
                            int r = (p0[2] + p0[6] + p1[2] + p1[6]) >> 2;
                            int g = (p0[1] + p0[5] + p1[1] + p1[5]) >> 2;
                            int b = (p0[0] + p0[4] + p1[0] + p1[4]) >> 2;
                            y0[x] = (byte)((77 * p0[2] + 150 * p0[1] + 29 * p0[0] + 128) >> 8);
                            y0[x + 1] = (byte)((77 * p0[6] + 150 * p0[5] + 29 * p0[4] + 128) >> 8);
                            y1[x] = (byte)((77 * p1[2] + 150 * p1[1] + 29 * p1[0] + 128) >> 8);
                            y1[x + 1] = (byte)((77 * p1[6] + 150 * p1[5] + 29 * p1[4] + 128) >> 8);
                            uv[0] = (byte)Math.Max(0, Math.Min(255, ((-43 * r - 85 * g + 128 * b + 128) >> 8) + 128));
                            uv[1] = (byte)Math.Max(0, Math.Min(255, ((128 * r - 107 * g - 21 * b + 128) >> 8) + 128));
                            uv += 2;
                        }
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return nv12;
        }

        public void Dispose()
        {
            if (_inType != null) { Marshal.ReleaseComObject(_inType); _inType = null; }
            if (_outType != null) { Marshal.ReleaseComObject(_outType); _outType = null; }
            if (_mft != null) { Marshal.ReleaseComObject(_mft); _mft = null; }
            if (_coInited) { MF.CoUninitialize(); _coInited = false; }
        }
    }
}
