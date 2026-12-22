using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace iDisplaySender
{
    /// <summary>
    /// 系统音频采集（WASAPI Loopback）：抓取默认播放设备的混音，
    /// 重采样为 16kHz / 单声道 / 16bit PCM，通过 OnPcmData 回调输出。
    /// 设计原则：任何环节失败都静默降级，绝不影响视频投屏主流程。
    /// </summary>
    internal class AudioCapturer : IDisposable
    {
        public const int TargetRate = 16000;
        public const int TargetChannels = 1;
        public const int BitsPerSample = 16;

        public event Action<byte[]> OnPcmData;
        public event Action<string> OnError;

        private IAudioClient _client;
        private IAudioCaptureClient _capture;
        private Thread _thread;
        private volatile bool _running;
        private WAVEFORMATEX _format;
        private double _phase;

        #region COM 常量
        private const int E_RENDER = 0;
        private const int E_CONSOLE = 0;
        private const int DEVICE_STATE_ACTIVE = 0x00000001;
        private const int CLSCTX_ALL = 0x17;
        private const int AUDCLNT_SHAREMODE_SHARED = 0;
        private const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        private const string IID_IAudioClient = "1CB9AD4C-DBFA-4c32-B178-C2F268A32FC5";
        private const string IID_IAudioCaptureClient = "C8ADBD64-E71E-48a0-A4DE-185C395CD317";
        #endregion

        #region COM 接口定义
        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct IntFloatUnion
        {
            [FieldOffset(0)] public int I;
            [FieldOffset(0)] public float F;
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
            [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams,
                [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
            [PreserveSig] int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
            [PreserveSig] int GetState(out int pdwState);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F268A32FC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, int streamFlags, long hnsBufferDuration,
                long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
            [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
            [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr eventHandle);
            [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioCaptureClient
        {
            [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
            [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead,
                out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject { }
        #endregion

        /// <summary>启动采集。成功返回 true；失败返回 false 并通过 OnError 告知原因。</summary>
        public bool Start()
        {
            try
            {
                IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                IMMDevice device;
                int hr = enumerator.GetDefaultAudioEndpoint(E_RENDER, E_CONSOLE, out device);
                if (hr < 0 || device == null) throw new Exception("无默认播放设备 (hr=" + hr + ")");

                object clientObj;
                Guid iidClient = new Guid(IID_IAudioClient);
                hr = device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out clientObj);
                if (hr < 0 || clientObj == null) throw new Exception("激活音频客户端失败 (hr=" + hr + ")");
                _client = (IAudioClient)clientObj;

                IntPtr fmtPtr;
                hr = _client.GetMixFormat(out fmtPtr);
                if (hr < 0 || fmtPtr == IntPtr.Zero) throw new Exception("获取混音格式失败 (hr=" + hr + ")");
                _format = (WAVEFORMATEX)Marshal.PtrToStructure(fmtPtr, typeof(WAVEFORMATEX));

                // 环回必须用设备 mix format 初始化
                hr = _client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK,
                                        0, 0, fmtPtr, IntPtr.Zero);
                Marshal.FreeCoTaskMem(fmtPtr);
                if (hr < 0) throw new Exception("初始化环回失败 (hr=" + hr + ")");

                object capObj;
                Guid iidCap = new Guid(IID_IAudioCaptureClient);
                hr = _client.GetService(ref iidCap, out capObj);
                if (hr < 0 || capObj == null) throw new Exception("获取采集服务失败 (hr=" + hr + ")");
                _capture = (IAudioCaptureClient)capObj;

                hr = _client.Start();
                if (hr < 0) throw new Exception("启动采集失败 (hr=" + hr + ")");

                _phase = 0;
                _running = true;
                _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "AudioCapture" };
                _thread.Start();
                return true;
            }
            catch (Exception ex)
            {
                ReportError("声音采集不可用: " + ex.Message);
                Dispose();
                return false;
            }
        }

        private void CaptureLoop()
        {
            while (_running)
            {
                try
                {
                    uint packetLen = 0;
                    _capture.GetNextPacketSize(out packetLen);
                    while (packetLen > 0 && _running)
                    {
                        IntPtr data;
                        uint frames, flags;
                        ulong devPos, qpcPos;
                        int hr = _capture.GetBuffer(out data, out frames, out flags, out devPos, out qpcPos);
                        if (hr >= 0 && frames > 0 && data != IntPtr.Zero)
                        {
                            byte[] pcm = ConvertFrames(data, frames);
                            if (pcm != null && pcm.Length > 0)
                            {
                                Action<byte[]> h = OnPcmData;
                                if (h != null) h(pcm);
                            }
                        }
                        if (hr >= 0) _capture.ReleaseBuffer(frames);
                        _capture.GetNextPacketSize(out packetLen);
                    }
                }
                catch (Exception ex)
                {
                    ReportError("声音采集中断: " + ex.Message);
                    break;
                }
                Thread.Sleep(20);
            }
        }

        /// <summary>把设备原生格式（float32 或 PCM16 交错）转成 16kHz 单声道 16bit 小端 PCM。</summary>
        private byte[] ConvertFrames(IntPtr data, uint frames)
        {
            int ch = _format.nChannels;
            int bits = _format.wBitsPerSample;
            bool isFloat = _format.wFormatTag == 3 && bits == 32;
            bool is16 = bits == 16;
            if (!isFloat && !is16) return null;
            if (ch <= 0) return null;

            int bytesPerSample = bits / 8;
            double step = (double)TargetRate / (double)_format.nSamplesPerSec;
            if (step <= 0 || step > 1.5) step = 1.0; // 异常采样率保护

            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter bw = new BinaryWriter(ms))
            {
                for (uint i = 0; i < frames; i++)
                {
                    double sum = 0;
                    for (int c = 0; c < ch; c++)
                    {
                        long offset = (long)(i * ch + c) * bytesPerSample;
                        double v = 0;
                        if (isFloat)
                        {
                            IntFloatUnion u = new IntFloatUnion();
                            u.I = Marshal.ReadInt32(data, (int)offset);
                            v = u.F;
                            if (v > 1) v = 1; if (v < -1) v = -1;
                        }
                        else
                        {
                            short s = Marshal.ReadInt16(data, (int)offset);
                            v = s / 32768.0;
                        }
                        sum += v;
                    }
                    double mono = sum / ch;

                    _phase += step;
                    if (_phase >= 1.0)
                    {
                        _phase -= 1.0;
                        int sample = (int)(mono * 32767.0);
                        if (sample > 32767) sample = 32767;
                        if (sample < -32768) sample = -32768;
                        bw.Write((short)sample);
                    }
                }
                return ms.ToArray();
            }
        }

        private void ReportError(string m)
        {
            Action<string> h = OnError;
            if (h != null) h(m);
        }

        public void Dispose()
        {
            _running = false;
            if (_thread != null)
            {
                try { _thread.Join(500); } catch { }
                _thread = null;
            }
            try { if (_client != null) _client.Stop(); } catch { }
            if (_capture != null) { try { Marshal.ReleaseComObject(_capture); } catch { } _capture = null; }
            if (_client != null) { try { Marshal.ReleaseComObject(_client); } catch { } _client = null; }
        }
    }
}
