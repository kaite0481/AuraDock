using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AuraDock.Services;

/// <summary>
/// 基于 Windows 系统内置 Media Foundation (IMFSourceReader + Advanced Video Processing) 的纯软件 RGB32 视频解码播放器。
/// 零第三方 NuGet 依赖，专门用于在 Win10 / 虚拟机精简驱动等 WPF MediaElement (WMP/EVR) 无法解码或报 0xC00D109B 的环境下接管视频桌面渲染。
/// </summary>
internal sealed class MfVideoPlayer : IDisposable
{
    #region Media Foundation COM Interop

    private const int MF_VERSION = 0x00020070;
    private const uint MF_SOURCE_READER_FIRST_VIDEO_STREAM = 0xFFFFFFFC;
    private const uint MF_SOURCE_READER_ALL_STREAMS = 0xFFFFFFFE;
    private const uint MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002;
    private const uint MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED = 0x00000010;

    private static readonly Guid MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING = new("0F81DA2C-B537-4672-A8B2-A681B17307A3");
    private static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public long hVal;
    }

    // 注意：.NET COM interop 不建议通过接口继承复用 IMFAttributes vtable，须在各接口显式按序声明基接口槽位

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3")]
    private interface IMFAttributes
    {
        void GetItem(ref Guid guidKey, IntPtr pValue);
        void GetItemType(ref Guid guidKey, out int pType);
        void CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        void Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        void GetUINT32(ref Guid guidKey, out uint punValue);
        void GetUINT64(ref Guid guidKey, out ulong punValue);
        void GetDouble(ref Guid guidKey, out double pfValue);
        void GetGUID(ref Guid guidKey, out Guid pguidValue);
        void GetStringLength(ref Guid guidKey, out uint pcchLength);
        void GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        void GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        void GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        void GetBlob(ref Guid guidKey, byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        void GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        void GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        void SetItem(ref Guid guidKey, IntPtr Value);
        void DeleteItem(ref Guid guidKey);
        void DeleteAllItems();
        void SetUINT32(ref Guid guidKey, uint unValue);
        void SetUINT64(ref Guid guidKey, ulong unValue);
        void SetDouble(ref Guid guidKey, double fValue);
        void SetGUID(ref Guid guidKey, ref Guid guidValue);
        void SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        void SetBlob(ref Guid guidKey, byte[] pBuf, uint cbBufSize);
        void SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        void LockStore();
        void UnlockStore();
        void GetCount(out uint pcItems);
        void GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        void CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555")]
    private interface IMFMediaType
    {
        void GetItem(ref Guid guidKey, IntPtr pValue);
        void GetItemType(ref Guid guidKey, out int pType);
        void CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        void Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        void GetUINT32(ref Guid guidKey, out uint punValue);
        void GetUINT64(ref Guid guidKey, out ulong punValue);
        void GetDouble(ref Guid guidKey, out double pfValue);
        void GetGUID(ref Guid guidKey, out Guid pguidValue);
        void GetStringLength(ref Guid guidKey, out uint pcchLength);
        void GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        void GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        void GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        void GetBlob(ref Guid guidKey, byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        void GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        void GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        void SetItem(ref Guid guidKey, IntPtr Value);
        void DeleteItem(ref Guid guidKey);
        void DeleteAllItems();
        void SetUINT32(ref Guid guidKey, uint unValue);
        void SetUINT64(ref Guid guidKey, ulong unValue);
        void SetDouble(ref Guid guidKey, double fValue);
        void SetGUID(ref Guid guidKey, ref Guid guidValue);
        void SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        void SetBlob(ref Guid guidKey, byte[] pBuf, uint cbBufSize);
        void SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        void LockStore();
        void UnlockStore();
        void GetCount(out uint pcItems);
        void GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        void CopyAllItems(IMFAttributes pDest);

        void GetMajorType(out Guid pguidMajorType);
        void IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool pfCompressed);
        void IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        void GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
        void FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045FA593-8799-42B8-BC8D-8968C6453507")]
    private interface IMFMediaBuffer
    {
        void Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        void Unlock();
        void GetCurrentLength(out uint pcbCurrentLength);
        void SetCurrentLength(uint cbCurrentLength);
        void GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4")]
    private interface IMFSample
    {
        void GetItem(ref Guid guidKey, IntPtr pValue);
        void GetItemType(ref Guid guidKey, out int pType);
        void CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        void Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        void GetUINT32(ref Guid guidKey, out uint punValue);
        void GetUINT64(ref Guid guidKey, out ulong punValue);
        void GetDouble(ref Guid guidKey, out double pfValue);
        void GetGUID(ref Guid guidKey, out Guid pguidValue);
        void GetStringLength(ref Guid guidKey, out uint pcchLength);
        void GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        void GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        void GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        void GetBlob(ref Guid guidKey, byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        void GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        void GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        void SetItem(ref Guid guidKey, IntPtr Value);
        void DeleteItem(ref Guid guidKey);
        void DeleteAllItems();
        void SetUINT32(ref Guid guidKey, uint unValue);
        void SetUINT64(ref Guid guidKey, ulong unValue);
        void SetDouble(ref Guid guidKey, double fValue);
        void SetGUID(ref Guid guidKey, ref Guid guidValue);
        void SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        void SetBlob(ref Guid guidKey, byte[] pBuf, uint cbBufSize);
        void SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        void LockStore();
        void UnlockStore();
        void GetCount(out uint pcItems);
        void GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        void CopyAllItems(IMFAttributes pDest);

        void GetSampleFlags(out uint pdwSampleFlags);
        void SetSampleFlags(uint dwSampleFlags);
        void GetSampleTime(out long phnsSampleTime);
        void SetSampleTime(long hnsSampleTime);
        void GetSampleDuration(out long phnsSampleDuration);
        void SetSampleDuration(long hnsSampleDuration);
        void GetBufferCount(out uint pdwBufferCount);
        void GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        void ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        void AddBuffer(IMFMediaBuffer pBuffer);
        void RemoveBufferByIndex(uint dwIndex);
        void RemoveAllBuffers();
        void GetTotalLength(out uint pcbTotalLength);
        void CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("70AE66F2-C809-4E4F-8915-BDCB406B7993")]
    private interface IMFSourceReader
    {
        void GetStreamSelection(uint dwStreamIndex, out bool pfSelected);
        void SetStreamSelection(uint dwStreamIndex, bool fSelected);
        void GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType ppMediaType);
        void GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType ppMediaType);
        void SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
        void SetCurrentPosition(ref Guid guidTimeFormat, ref PropVariant varPosition);
        void ReadSample(uint dwStreamIndex, uint dwControlFlags, out uint pdwActualStreamIndex, out uint pdwStreamFlags, out long pllTimestamp, out IMFSample? ppSample);
        void Flush(uint dwStreamIndex);
        void GetServiceForStream(uint dwStreamIndex, ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
        void GetPresentationAttribute(uint dwStreamIndex, ref Guid guidAttribute, out PropVariant pvarAttribute);
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(int version, int dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateSourceReaderFromURL(string pwszURL, IMFAttributes pAttributes, out IMFSourceReader ppSourceReader);

    #endregion

    private readonly string _path;
    private readonly Dispatcher _dispatcher;
    private readonly Action<WriteableBitmap> _onBitmapReady;
    private readonly Action<string> _onError;
    private readonly Action _presentAction;

    private readonly object _mailboxLock = new();
    private readonly ManualResetEventSlim _pauseEvent = new(true);
    private readonly CancellationTokenSource _cts = new();

    private byte[]? _decodeBuf;
    private byte[]? _readyBuf;
    private byte[]? _uiBuf;
    private int _readyW;
    private int _readyH;
    private int _uiW;
    private int _uiH;
    private int _renderQueued;
    private WriteableBitmap? _wb;

    private Thread? _thread;
    private volatile bool _running;
    private bool _disposed;

    public MfVideoPlayer(
        string path,
        Dispatcher dispatcher,
        Action<WriteableBitmap> onBitmapReady,
        Action<string> onError)
    {
        _path = path;
        _dispatcher = dispatcher;
        _onBitmapReady = onBitmapReady;
        _onError = onError;
        _presentAction = PresentLatestFrame;
    }

    public void Start(bool paused = false)
    {
        if (_disposed || _running) return;
        if (paused) _pauseEvent.Reset();
        else _pauseEvent.Set();

        _running = true;
        _thread = new Thread(DecodeLoop)
        {
            IsBackground = true,
            Name = "AuraDock.MfVideoDecoder"
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Pause()
    {
        if (!_disposed)
            _pauseEvent.Reset();
    }

    public void Resume()
    {
        if (!_disposed && _running)
            _pauseEvent.Set();
    }

    public void Stop()
    {
        _running = false;
        try { _cts.Cancel(); } catch { }
        try { _pauseEvent.Set(); } catch { }
        _wb = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        try { _pauseEvent.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }

    private void DecodeLoop()
    {
        var token = _cts.Token;
        bool mfStarted = false;
        IMFSourceReader? reader = null;
        IMFAttributes? attrs = null;
        IMFMediaType? reqType = null;

        try
        {
            int hr = MFStartup(MF_VERSION, 0);
            if (hr < 0)
                throw Marshal.GetExceptionForHR(hr) ?? new COMException("MFStartup 失败", hr);
            mfStarted = true;

            hr = MFCreateAttributes(out attrs, 1);
            if (hr < 0)
                throw Marshal.GetExceptionForHR(hr) ?? new COMException("MFCreateAttributes 失败", hr);

            Guid kAdvProc = MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING;
            attrs.SetUINT32(ref kAdvProc, 1);

            hr = MFCreateSourceReaderFromURL(_path, attrs, out reader);
            if (hr < 0)
                throw Marshal.GetExceptionForHR(hr) ?? new COMException("无法打开视频文件", hr);

            reader.SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS, false);
            reader.SetStreamSelection(MF_SOURCE_READER_FIRST_VIDEO_STREAM, true);

            hr = MFCreateMediaType(out reqType);
            if (hr < 0)
                throw Marshal.GetExceptionForHR(hr) ?? new COMException("MFCreateMediaType 失败", hr);

            Guid kMaj = MF_MT_MAJOR_TYPE, vVid = MFMediaType_Video;
            Guid kSub = MF_MT_SUBTYPE, vRgb32 = MFVideoFormat_RGB32;
            reqType.SetGUID(ref kMaj, ref vVid);
            reqType.SetGUID(ref kSub, ref vRgb32);
            reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, IntPtr.Zero, reqType);

            ReadFormat(reader, out int width, out int height, out int stride);

            var clock = Stopwatch.StartNew();
            long baseTs = -1;
            long baseMs = 0;
            int passFrames = 0;
            int totalFrames = 0;

            while (_running && !token.IsCancellationRequested)
            {
                if (!_pauseEvent.IsSet)
                {
                    try { _pauseEvent.Wait(token); }
                    catch (OperationCanceledException) { break; }
                    baseTs = -1;
                }

                if (!_running || token.IsCancellationRequested) break;

                reader.ReadSample(
                    MF_SOURCE_READER_FIRST_VIDEO_STREAM,
                    0,
                    out _,
                    out uint streamFlags,
                    out long sampleTs,
                    out IMFSample? sample);

                if ((streamFlags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) != 0)
                {
                    ReadFormat(reader, out width, out height, out stride);
                }

                if (sample != null)
                {
                    try
                    {
                        if (width > 0 && height > 0)
                        {
                            // 时间戳节流：按视频原始帧率播放，避免空耗 CPU
                            if (sampleTs >= 0)
                            {
                                if (baseTs < 0)
                                {
                                    baseTs = sampleTs;
                                    baseMs = clock.ElapsedMilliseconds;
                                }
                                else
                                {
                                    long targetMs = baseMs + (sampleTs - baseTs) / 10000L;
                                    long waitMs = targetMs - clock.ElapsedMilliseconds;
                                    if (waitMs > 5000)
                                    {
                                        baseTs = sampleTs;
                                        baseMs = clock.ElapsedMilliseconds;
                                    }
                                    else
                                    {
                                        while (waitMs > 2 && _running && _pauseEvent.IsSet && !token.IsCancellationRequested)
                                        {
                                            int slice = (int)Math.Min(waitMs, 50);
                                            if (token.WaitHandle.WaitOne(slice)) break;
                                            waitMs = targetMs - clock.ElapsedMilliseconds;
                                        }
                                    }
                                }
                            }

                            if (!_running || token.IsCancellationRequested) break;

                            CopySampleToMailbox(sample, width, height, stride);
                            passFrames++;
                            totalFrames++;
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(sample);
                    }
                }

                if ((streamFlags & MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                {
                    if (passFrames == 0)
                    {
                        if (totalFrames == 0)
                            throw new InvalidDataException("视频未包含可解码图像帧");
                        break;
                    }

                    passFrames = 0;
                    baseTs = -1;
                    var zeroPos = new PropVariant { vt = 20, hVal = 0 }; // VT_I8 = 0
                    Guid guidTimeFormat = Guid.Empty;
                    reader.SetCurrentPosition(ref guidTimeFormat, ref zeroPos);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消退出
        }
        catch (Exception ex)
        {
            if (_running && !token.IsCancellationRequested)
            {
                string msg = string.IsNullOrWhiteSpace(ex.Message) ? $"视频解码失败 (0x{ex.HResult:X8})" : ex.Message;
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_disposed && _running)
                        _onError(msg);
                }));
            }
        }
        finally
        {
            if (reqType != null) try { Marshal.ReleaseComObject(reqType); } catch { }
            if (reader != null) try { Marshal.ReleaseComObject(reader); } catch { }
            if (attrs != null) try { Marshal.ReleaseComObject(attrs); } catch { }
            if (mfStarted) try { MFShutdown(); } catch { }
        }
    }

    private static void ReadFormat(IMFSourceReader reader, out int width, out int height, out int stride)
    {
        reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, out IMFMediaType cur);
        try
        {
            Guid kSize = MF_MT_FRAME_SIZE;
            cur.GetUINT64(ref kSize, out ulong packed);
            width = (int)(packed >> 32);
            height = (int)(packed & 0xFFFFFFFF);
            stride = width * 4;

            try
            {
                Guid kStride = MF_MT_DEFAULT_STRIDE;
                cur.GetUINT32(ref kStride, out uint rawStride);
                int parsed = unchecked((int)rawStride);
                if (parsed != 0) stride = parsed;
            }
            catch { }
        }
        finally
        {
            Marshal.ReleaseComObject(cur);
        }
    }

    private void CopySampleToMailbox(IMFSample sample, int width, int height, int stride)
    {
        int rowBytes = width * 4;
        int frameBytes = rowBytes * height;
        if (_decodeBuf == null || _decodeBuf.Length != frameBytes)
            _decodeBuf = new byte[frameBytes];

        sample.ConvertToContiguousBuffer(out IMFMediaBuffer buf);
        try
        {
            buf.Lock(out IntPtr ptr, out _, out uint curLen);
            try
            {
                if (curLen == 0) return;

                if (stride == rowBytes && curLen >= (uint)frameBytes)
                {
                    Marshal.Copy(ptr, _decodeBuf, 0, frameBytes);
                }
                else
                {
                    int absStride = Math.Max(rowBytes, Math.Abs(stride));
                    int maxRows = (int)(curLen / (uint)absStride);
                    int rows = Math.Min(height, maxRows);
                    bool bottomUp = stride < 0;

                    for (int y = 0; y < rows; y++)
                    {
                        int srcRow = bottomUp ? (rows - 1 - y) : y;
                        Marshal.Copy(IntPtr.Add(ptr, srcRow * absStride), _decodeBuf, y * rowBytes, rowBytes);
                    }
                }
            }
            finally
            {
                buf.Unlock();
            }
        }
        finally
        {
            Marshal.ReleaseComObject(buf);
        }

        lock (_mailboxLock)
        {
            (_decodeBuf, _readyBuf) = (_readyBuf, _decodeBuf);
            _readyW = width;
            _readyH = height;
        }

        if (_running && Interlocked.CompareExchange(ref _renderQueued, 1, 0) == 0)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Render, _presentAction);
        }
    }

    private void PresentLatestFrame()
    {
        Interlocked.Exchange(ref _renderQueued, 0);
        if (_disposed || !_running) return;

        int w, h;
        lock (_mailboxLock)
        {
            if (_readyBuf == null || _readyW <= 0 || _readyH <= 0) return;
            (_uiBuf, _readyBuf) = (_readyBuf, _uiBuf);
            w = _readyW;
            h = _readyH;
        }

        if (_uiBuf == null) return;
        int expectedBytes = w * h * 4;
        if (_uiBuf.Length != expectedBytes) return;

        bool created = false;
        if (_wb == null || _uiW != w || _uiH != h)
        {
            // MFVideoFormat_RGB32 第 4 字节未定义（常为 0），必须使用 Bgr32 以忽略 Alpha
            _wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
            _uiW = w;
            _uiH = h;
            created = true;
        }

        _wb.Lock();
        try
        {
            Marshal.Copy(_uiBuf, 0, _wb.BackBuffer, expectedBytes);
            _wb.AddDirtyRect(new Int32Rect(0, 0, w, h));
        }
        finally
        {
            _wb.Unlock();
        }

        if (created)
            _onBitmapReady(_wb);
    }
}
