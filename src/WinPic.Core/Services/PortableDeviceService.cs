using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using WinPic.Core.Models;

namespace WinPic.Core.Services;

public sealed record PortableMediaObject(
    string DeviceId,
    string ObjectId,
    string FileName,
    MediaType MediaType,
    long FileSize,
    DateTimeOffset TimestampLocal);

/// <summary>
/// Native Windows Portable Devices (WPD / MTP / PTP) service for discovering and importing photos &amp; videos
/// directly from USB-attached iPhones, Android phones, and digital cameras that do not expose a drive letter.
/// </summary>
public sealed class PortableDeviceService
{
    public IReadOnlyList<PortableDeviceInfo> GetConnectedDevices()
    {
        if (!OperatingSystem.IsWindows()) return [];

        var results = new List<PortableDeviceInfo>();
        IPortableDeviceManager? manager = null;

        try
        {
            var type = Type.GetTypeFromCLSID(WpdGuids.ClsidPortableDeviceManager)
                       ?? throw new COMException("WPD PortableDeviceManager CLSID not registered.");
            manager = (IPortableDeviceManager)Activator.CreateInstance(type)!;
            manager.RefreshDeviceList();

            uint count = 0;
            manager.GetDevices(null, ref count);
            if (count == 0) return results;

            var deviceIdPtrs = new IntPtr[count];
            manager.GetDevices(deviceIdPtrs, ref count);

            for (var i = 0; i < count; i++)
            {
                if (deviceIdPtrs[i] == IntPtr.Zero) continue;
                var id = Marshal.PtrToStringUni(deviceIdPtrs[i]);
                Marshal.FreeCoTaskMem(deviceIdPtrs[i]);
                if (string.IsNullOrWhiteSpace(id)) continue;

                var friendly = ReadDeviceString(id, manager.GetDeviceFriendlyName);
                var manufacturer = ReadDeviceString(id, manager.GetDeviceManufacturer);
                var description = ReadDeviceString(id, manager.GetDeviceDescription);

                if (string.IsNullOrWhiteSpace(friendly))
                {
                    friendly = !string.IsNullOrWhiteSpace(description) ? description : "Portable Device";
                }

                results.Add(new PortableDeviceInfo(id, friendly, manufacturer, description));
            }
        }
        catch
        {
            // Return whatever devices were successfully enumerated
        }
        finally
        {
            if (manager is not null) Marshal.FinalReleaseComObject(manager);
        }

        return results;
    }

    [SupportedOSPlatform("windows")]
    public PortableDeviceSession OpenSession(string deviceId) => new(deviceId);

    public IReadOnlyList<PortableMediaObject> EnumerateMedia(
        string deviceId,
        Action<int>? onScannedCount = null,
        CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) return [];

        using var session = OpenSession(deviceId);
        return session.EnumerateMedia(onScannedCount, ct);
    }

    private delegate int DeviceStringGetter(string deviceId, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[]? buffer, ref uint length);

    private static string ReadDeviceString(string deviceId, DeviceStringGetter getter)
    {
        try
        {
            uint len = 0;
            getter(deviceId, null, ref len);
            if (len <= 1) return string.Empty;

            var buf = new char[len];
            getter(deviceId, buf, ref len);
            return new string(buf, 0, (int)Math.Max(0, len - 1)).TrimEnd('\0').Trim();
        }
        catch
        {
            return string.Empty;
        }
    }
}

[SupportedOSPlatform("windows")]
public sealed class PortableDeviceSession : IDisposable
{
    private readonly string _deviceId;
    private IPortableDevice? _device;
    private IPortableDeviceContent? _content;
    private IPortableDeviceProperties? _properties;
    private IPortableDeviceResources? _resources;
    private readonly SemaphoreSlim _usbLock = new(1, 1);
    private bool _disposed;

    public PortableDeviceSession(string deviceId)
    {
        _deviceId = deviceId;

        // Prefer Free-Threaded Marshaler (FTM) CLSID so background threads can open/stream smoothly
        var deviceType = Type.GetTypeFromCLSID(WpdGuids.ClsidPortableDeviceFtm)
                         ?? Type.GetTypeFromCLSID(WpdGuids.ClsidPortableDevice)
                         ?? throw new COMException("WPD PortableDevice CLSID not registered.");

        _device = (IPortableDevice)Activator.CreateInstance(deviceType)!;

        var valuesType = Type.GetTypeFromCLSID(WpdGuids.ClsidPortableDeviceValues)!;
        var clientInfo = (IPortableDeviceValues)Activator.CreateInstance(valuesType)!;
        try
        {
            var keyName = WpdKeys.ClientName;
            var keyMajor = WpdKeys.ClientMajorVersion;
            var keySec = WpdKeys.ClientSecurityQualityOfService;
            clientInfo.SetStringValue(ref keyName, "WinPic");
            clientInfo.SetUnsignedIntegerValue(ref keyMajor, 1);
            clientInfo.SetUnsignedIntegerValue(ref keySec, 0x00020000); // SECURITY_IMPERSONATION

            var hr = _device.Open(deviceId, clientInfo);
            Marshal.ThrowExceptionForHR(hr);
        }
        finally
        {
            Marshal.FinalReleaseComObject(clientInfo);
        }

        Marshal.ThrowExceptionForHR(_device.Content(out _content));
        Marshal.ThrowExceptionForHR(_content.Properties(out _properties));
        Marshal.ThrowExceptionForHR(_content.Transfer(out _resources));
    }

    public IReadOnlyList<PortableMediaObject> EnumerateMedia(Action<int>? onScannedCount = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var keyColType = Type.GetTypeFromCLSID(WpdGuids.ClsidPortableDeviceKeyCollection)!;
        var keysToRead = (IPortableDeviceKeyCollection)Activator.CreateInstance(keyColType)!;
        try
        {
            var kType = WpdKeys.ObjectContentType;
            var kOrigName = WpdKeys.ObjectOriginalFileName;
            var kName = WpdKeys.ObjectName;
            var kSize = WpdKeys.ObjectSize;
            var kCreated = WpdKeys.ObjectDateCreated;
            var kModified = WpdKeys.ObjectDateModified;

            keysToRead.Add(ref kType);
            keysToRead.Add(ref kOrigName);
            keysToRead.Add(ref kName);
            keysToRead.Add(ref kSize);
            keysToRead.Add(ref kCreated);
            keysToRead.Add(ref kModified);

            var media = new List<PortableMediaObject>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<string>();
            stack.Push("DEVICE");
            visited.Add("DEVICE");

            var idPtrBatch = new IntPtr[32];

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var parentId = stack.Pop();

                var enumHr = _content!.EnumObjects(0, parentId, null, out var enumIds);
                if (enumHr < 0 || enumIds is null)
                {
                    continue;
                }

                try
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        Array.Clear(idPtrBatch);
                        uint fetched = 0;
                        var nextHr = enumIds.Next((uint)idPtrBatch.Length, idPtrBatch, out fetched);
                        if (nextHr < 0 || fetched == 0) break;

                        for (var i = 0; i < fetched; i++)
                        {
                            if (idPtrBatch[i] == IntPtr.Zero) continue;
                            var objId = Marshal.PtrToStringUni(idPtrBatch[i]);
                            Marshal.FreeCoTaskMem(idPtrBatch[i]);
                            idPtrBatch[i] = IntPtr.Zero;

                            if (string.IsNullOrEmpty(objId)) continue;

                            // CRITICAL: IPortableDeviceProperties::GetValues returns S_FALSE (1) whenever some requested keys
                            // are missing on a storage/folder object (e.g., Internal Storage & DCIM don't have ObjectSize).
                            // Only negative HRESULTs (< 0) indicate failure!
                            var propHr = _properties!.GetValues(objId, keysToRead, out var props);
                            if (propHr < 0 || props is null)
                            {
                                continue;
                            }

                            try
                            {
                                var kCt = WpdKeys.ObjectContentType;
                                var hasContentType = props.GetGuidValue(ref kCt, out var contentType) >= 0;

                                if (hasContentType &&
                                    (contentType == WpdGuids.ContentTypeFolder ||
                                     contentType == WpdGuids.ContentTypeFunctionalObject ||
                                     contentType == WpdGuids.ContentTypeImageAlbum ||
                                     contentType == WpdGuids.ContentTypeVideoAlbum))
                                {
                                    if (visited.Add(objId))
                                    {
                                        stack.Push(objId);
                                    }
                                    continue;
                                }

                                // Prefer WPD_OBJECT_ORIGINAL_FILE_NAME (iPhone puts IMG_xxxx.HEIC here while Name is internal ID)
                                var fileName = TryGetString(props, WpdKeys.ObjectOriginalFileName);
                                if (string.IsNullOrWhiteSpace(fileName))
                                {
                                    fileName = TryGetString(props, WpdKeys.ObjectName);
                                }

                                MediaType mediaType;
                                if (!string.IsNullOrWhiteSpace(fileName) &&
                                    MediaFileExtensions.TryClassify(fileName.AsSpan(), out mediaType))
                                {
                                    // Classified by file extension
                                }
                                else if (hasContentType && contentType == WpdGuids.ContentTypeImage)
                                {
                                    mediaType = MediaType.Photo;
                                    if (string.IsNullOrWhiteSpace(fileName)) fileName = $"{objId}.jpg";
                                    else if (string.IsNullOrEmpty(Path.GetExtension(fileName))) fileName += ".jpg";
                                }
                                else if (hasContentType && contentType == WpdGuids.ContentTypeVideo)
                                {
                                    mediaType = MediaType.Video;
                                    if (string.IsNullOrWhiteSpace(fileName)) fileName = $"{objId}.mov";
                                    else if (string.IsNullOrEmpty(Path.GetExtension(fileName))) fileName += ".mov";
                                }
                                else
                                {
                                    // Unknown container/association? Try recursing if not already visited and has no extension
                                    if (string.IsNullOrEmpty(Path.GetExtension(fileName)) && visited.Add(objId))
                                    {
                                        stack.Push(objId);
                                    }
                                    continue;
                                }

                                long size = 0;
                                var kSz = WpdKeys.ObjectSize;
                                if (props.GetUnsignedLargeIntegerValue(ref kSz, out var uSize) >= 0)
                                {
                                    size = (long)uSize;
                                }

                                var ts = TryGetDate(props, WpdKeys.ObjectDateCreated)
                                         ?? TryGetDate(props, WpdKeys.ObjectDateModified)
                                         ?? DateTimeOffset.Now;

                                media.Add(new PortableMediaObject(_deviceId, objId, fileName, mediaType, size, ts));
                                if (media.Count % 25 == 0)
                                {
                                    onScannedCount?.Invoke(media.Count);
                                }
                            }
                            finally
                            {
                                Marshal.FinalReleaseComObject(props);
                            }
                        }

                        if (nextHr != 0) break; // S_FALSE (1) means end of enumeration
                    }
                }
                finally
                {
                    Marshal.FinalReleaseComObject(enumIds);
                }
            }

            onScannedCount?.Invoke(media.Count);
            return media;
        }
        finally
        {
            Marshal.FinalReleaseComObject(keysToRead);
        }
    }

    public async Task<byte[]?> TryReadThumbnailBytesAsync(string objectId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _usbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return null;

            var keyThumb = WpdKeys.ResourceThumbnail;
            uint optimalBufSize = 0;
            var hr = _resources!.GetStream(objectId, ref keyThumb, 0 /* STGM_READ */, ref optimalBufSize, out var comStream);
            if (hr < 0 || comStream is null)
            {
                return null;
            }

            try
            {
                var bufSize = (int)Math.Clamp(optimalBufSize == 0 ? 65536u : optimalBufSize, 16384u, 262144u);
                var buffer = new byte[bufSize];
                var bytesReadPtr = Marshal.AllocCoTaskMem(sizeof(int));
                using var ms = new MemoryStream(32768);

                try
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        comStream.Read(buffer, buffer.Length, bytesReadPtr);
                        var read = Marshal.ReadInt32(bytesReadPtr);
                        if (read <= 0) break;
                        ms.Write(buffer, 0, read);
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(bytesReadPtr);
                }

                return ms.Length > 0 ? ms.ToArray() : null;
            }
            finally
            {
                Marshal.FinalReleaseComObject(comStream);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            _usbLock.Release();
        }
    }

    /// <summary>
    /// Reads only the leading header bytes (default 128 KB) of a media object via WPD_RESOURCE_DEFAULT.
    /// Fast (~15 ms over USB) and captures embedded EXIF/GPS blocks from JPEG and HEIC photos without transferring multi-MB payloads.
    /// </summary>
    public async Task<byte[]?> TryReadObjectHeaderBytesAsync(string objectId, int maxBytes = 131072, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _usbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return null;

            var keyDefault = WpdKeys.ResourceDefault;
            uint optimalBufSize = 0;
            var hr = _resources!.GetStream(objectId, ref keyDefault, 0 /* STGM_READ */, ref optimalBufSize, out var comStream);
            if (hr < 0 || comStream is null)
            {
                return null;
            }

            try
            {
                var chunkSize = (int)Math.Clamp(optimalBufSize == 0 ? 65536u : optimalBufSize, 16384u, 65536u);
                var buffer = new byte[chunkSize];
                var bytesReadPtr = Marshal.AllocCoTaskMem(sizeof(int));
                using var ms = new MemoryStream(Math.Min(maxBytes, 131072));

                try
                {
                    while (ms.Length < maxBytes)
                    {
                        ct.ThrowIfCancellationRequested();
                        var toRead = (int)Math.Min(buffer.Length, maxBytes - ms.Length);
                        comStream.Read(buffer, toRead, bytesReadPtr);
                        var read = Marshal.ReadInt32(bytesReadPtr);
                        if (read <= 0) break;
                        ms.Write(buffer, 0, read);
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(bytesReadPtr);
                }

                return ms.Length > 0 ? ms.ToArray() : null;
            }
            finally
            {
                Marshal.FinalReleaseComObject(comStream);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            _usbLock.Release();
        }
    }

    public async Task<bool> TryDeleteObjectAsync(string objectId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _usbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return false;

            var colType = Type.GetTypeFromCLSID(WpdGuids.ClsidPortableDevicePropVariantCollection)!;
            var idCol = (IPortableDevicePropVariantCollection)Activator.CreateInstance(colType)!;
            try
            {
                var pv = new PropVariant
                {
                    vt = 31, // VT_LPWSTR
                    ptrVal = Marshal.StringToCoTaskMemUni(objectId)
                };
                try
                {
                    idCol.Add(ref pv);
                }
                finally
                {
                    WpdNative.PropVariantClear(ref pv);
                }

                var hr = _content!.Delete(0 /* PORTABLE_DEVICE_DELETE_NO_RECURSION */, idCol, IntPtr.Zero);
                return hr >= 0;
            }
            finally
            {
                Marshal.FinalReleaseComObject(idCol);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            _usbLock.Release();
        }
    }

    public async Task CopyObjectToFileAsync(string objectId, string destinationPath, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _usbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var keyDefault = WpdKeys.ResourceDefault;
            uint optimalBufSize = 0;
            var hr = _resources!.GetStream(objectId, ref keyDefault, 0 /* STGM_READ */, ref optimalBufSize, out var comStream);
            Marshal.ThrowExceptionForHR(hr);

            if (comStream is null)
            {
                throw new IOException($"Device returned a null stream for object {objectId}.");
            }

            try
            {
                var bufSize = (int)Math.Clamp(optimalBufSize == 0 ? 262144u : optimalBufSize, 65536u, 1024u * 1024u);
                var buffer = new byte[bufSize];
                var bytesReadPtr = Marshal.AllocCoTaskMem(sizeof(int));

                try
                {
                    await using var fs = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufSize, useAsync: true);
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        comStream.Read(buffer, buffer.Length, bytesReadPtr);
                        var read = Marshal.ReadInt32(bytesReadPtr);
                        if (read <= 0) break;
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(bytesReadPtr);
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(comStream);
            }
        }
        finally
        {
            _usbLock.Release();
        }
    }

    private static string TryGetString(IPortableDeviceValues props, PropertyKey key)
    {
        return props.GetStringValue(ref key, out var val) == 0 && !string.IsNullOrWhiteSpace(val)
            ? val.Trim()
            : string.Empty;
    }

    private static DateTimeOffset? TryGetDate(IPortableDeviceValues props, PropertyKey key)
    {
        if (props.GetValue(ref key, out var pv) != 0) return null;
        try
        {
            // VT_DATE = 7 (OLE Automation double date — standard on WPD/iPhone)
            if (pv.vt == 7 && pv.doubleVal > 1.0 && pv.doubleVal < 2958465.0)
            {
                var dt = DateTime.FromOADate(pv.doubleVal);
                return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Local));
            }
            // VT_FILETIME = 64
            if (pv.vt == 64 && pv.longVal > 0)
            {
                return DateTimeOffset.FromFileTime(pv.longVal).ToLocalTime();
            }
            // VT_LPWSTR = 31
            if (pv.vt == 31 && pv.ptrVal != IntPtr.Zero)
            {
                var str = Marshal.PtrToStringUni(pv.ptrVal);
                if (DateTimeOffset.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
                {
                    return parsed;
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            WpdNative.PropVariantClear(ref pv);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _usbLock.Dispose();

        if (_resources is not null) { Marshal.FinalReleaseComObject(_resources); _resources = null; }
        if (_properties is not null) { Marshal.FinalReleaseComObject(_properties); _properties = null; }
        if (_content is not null) { Marshal.FinalReleaseComObject(_content); _content = null; }
        if (_device is not null)
        {
            try { _device.Close(); } catch { }
            Marshal.FinalReleaseComObject(_device);
            _device = null;
        }
    }
}

#region Verified Windows SDK (10.0.22621.0) WPD COM Interop

internal static class WpdGuids
{
    public static readonly Guid ClsidPortableDeviceManager = new("0af10cec-2ecd-4b92-9581-34f6ae0637f3");
    public static readonly Guid ClsidPortableDevice = new("728a21c5-3d9e-48d7-9810-864848f0f404");
    public static readonly Guid ClsidPortableDeviceFtm = new("f7c0039a-4762-488a-b4b3-760ef9a1ba9b");
    public static readonly Guid ClsidPortableDeviceValues = new("0c15d503-d017-47ce-9016-7b3f978721cc");
    public static readonly Guid ClsidPortableDeviceKeyCollection = new("de2d022d-2480-43be-97f0-d1fa2cf98f4f");
    public static readonly Guid ClsidPortableDevicePropVariantCollection = new("08a99e2f-6d6d-4b80-af5a-baf2bcbe4cb9");

    public static readonly Guid ContentTypeFunctionalObject = new("99ed0160-17ff-4c44-9d98-1d7a6f941921");
    public static readonly Guid ContentTypeFolder = new("27e2e392-a111-48e0-ab0c-e17705a05f85");
    public static readonly Guid ContentTypeImage = new("ef2107d5-a52a-4243-a26b-62d4176d7603");
    public static readonly Guid ContentTypeVideo = new("9261b03c-3d78-4519-85e3-02c5e1f50bb9");
    public static readonly Guid ContentTypeImageAlbum = new("75793148-15f5-4a30-a813-54ed8a37e226");
    public static readonly Guid ContentTypeVideoAlbum = new("012b0db7-d4c1-45d6-b081-94b87779614f");
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct PropertyKey(Guid fmtid, uint pid)
{
    public Guid fmtid = fmtid;
    public uint pid = pid;
}

internal static class WpdKeys
{
    private static readonly Guid ObjectFmt = new("ef6b490d-5cd8-437a-affc-da8b60ee4a3c");
    private static readonly Guid ClientFmt = new("204d9f0c-2292-4080-9f42-40664e70f859");
    private static readonly Guid ResourceFmt = new("e81e79be-34f0-41bf-b53f-f1a06ae87842");
    private static readonly Guid ResourceThumbFmt = new("c7c407ba-98fa-46b5-9960-23fec124cfde");

    public static readonly PropertyKey ObjectName = new(ObjectFmt, 4);
    public static readonly PropertyKey ObjectContentType = new(ObjectFmt, 7);
    public static readonly PropertyKey ObjectSize = new(ObjectFmt, 11);
    public static readonly PropertyKey ObjectOriginalFileName = new(ObjectFmt, 12);
    public static readonly PropertyKey ObjectDateCreated = new(ObjectFmt, 18);
    public static readonly PropertyKey ObjectDateModified = new(ObjectFmt, 19);

    public static readonly PropertyKey ClientName = new(ClientFmt, 2);
    public static readonly PropertyKey ClientMajorVersion = new(ClientFmt, 3);
    public static readonly PropertyKey ClientSecurityQualityOfService = new(ClientFmt, 8);

    public static readonly PropertyKey ResourceDefault = new(ResourceFmt, 0);
    public static readonly PropertyKey ResourceThumbnail = new(ResourceThumbFmt, 0);
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant
{
    [FieldOffset(0)] public ushort vt;
    [FieldOffset(8)] public long longVal;
    [FieldOffset(8)] public double doubleVal;
    [FieldOffset(8)] public IntPtr ptrVal;
}

internal static class WpdNative
{
    [DllImport("ole32.dll")]
    public static extern int PropVariantClear(ref PropVariant pvar);
}

[ComImport, Guid("a1567595-4c2f-4574-a6fa-ecef917b9a40"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceManager
{
    [PreserveSig] int GetDevices([In, Out, MarshalAs(UnmanagedType.LPArray)] IntPtr[]? pPnPDeviceIDs, ref uint pcPnPDeviceIDs);
    [PreserveSig] int RefreshDeviceList();
    [PreserveSig] int GetDeviceFriendlyName([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[]? pDeviceFriendlyName, ref uint pcchDeviceFriendlyName);
    [PreserveSig] int GetDeviceDescription([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[]? pDeviceDescription, ref uint pcchDeviceDescription);
    [PreserveSig] int GetDeviceManufacturer([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[]? pDeviceManufacturer, ref uint pcchDeviceManufacturer);
    [PreserveSig] int GetDeviceProperty([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, [MarshalAs(UnmanagedType.LPWStr)] string pszDevicePropertyName, IntPtr pData, ref uint pcbData, ref uint pdwType);
    [PreserveSig] int GetPrivateDevices([In, Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[]? pPnPDeviceIDs, ref uint pcPnPDeviceIDs);
}

[ComImport, Guid("625e2df8-6392-4cf0-9ad1-3cfa5f17775c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDevice
{
    [PreserveSig] int Open([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, IPortableDeviceValues pClientInfo);
    [PreserveSig] int SendCommand(uint dwFlags, IPortableDeviceValues pParameters, out IPortableDeviceValues ppResults);
    [PreserveSig] int Content(out IPortableDeviceContent ppContent);
    [PreserveSig] int Capabilities(out IntPtr ppCapabilities);
    [PreserveSig] int Cancel();
    [PreserveSig] int Close();
    [PreserveSig] int Advise(uint dwFlags, IntPtr pCallback, IPortableDeviceValues? pParameters, [MarshalAs(UnmanagedType.LPWStr)] out string ppszCookie);
    [PreserveSig] int Unadvise([MarshalAs(UnmanagedType.LPWStr)] string pszCookie);
    [PreserveSig] int GetPnPDeviceID([MarshalAs(UnmanagedType.LPWStr)] out string ppszPnPDeviceID);
}

[ComImport, Guid("6a96ed84-7c73-4480-9938-bf5af477d426"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceContent
{
    [PreserveSig] int EnumObjects(uint dwFlags, [MarshalAs(UnmanagedType.LPWStr)] string pszParentObjectID, IPortableDeviceValues? pFilter, out IEnumPortableDeviceObjectIDs ppEnum);
    [PreserveSig] int Properties(out IPortableDeviceProperties ppProperties);
    [PreserveSig] int Transfer(out IPortableDeviceResources ppResources);
    [PreserveSig] int CreateObjectWithPropertiesOnly(IPortableDeviceValues pValues, [MarshalAs(UnmanagedType.LPWStr)] ref string ppszObjectID);
    [PreserveSig] int CreateObjectWithPropertiesAndData(IPortableDeviceValues pValues, out IStream ppData, ref uint pdwOptimalWriteBufferSize, [MarshalAs(UnmanagedType.LPWStr)] ref string ppszCookie);
    [PreserveSig] int Delete(uint dwOptions, IPortableDevicePropVariantCollection pObjectIDs, IntPtr ppResults);
    [PreserveSig] int GetObjectIDsFromPersistentUniqueIDs(IntPtr pPersistentUniqueIDs, out IntPtr ppObjectIDs);
    [PreserveSig] int Cancel();
    [PreserveSig] int Move(IntPtr pObjectIDs, [MarshalAs(UnmanagedType.LPWStr)] string pszDestinationFolderObjectID, IntPtr ppResults);
    [PreserveSig] int Copy(IntPtr pObjectIDs, [MarshalAs(UnmanagedType.LPWStr)] string pszDestinationFolderObjectID, IntPtr ppResults);
}

[ComImport, Guid("10ece955-cf41-4728-bfa0-41eedf1bbf19"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEnumPortableDeviceObjectIDs
{
    [PreserveSig] int Next(uint cObjects, [In, Out, MarshalAs(UnmanagedType.LPArray)] IntPtr[] pObjIDs, out uint pcFetched);
    [PreserveSig] int Skip(uint cObjects);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone(out IEnumPortableDeviceObjectIDs ppEnum);
    [PreserveSig] int Cancel();
}

[ComImport, Guid("7f6d695c-03df-4439-a809-59266beee3a6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceProperties
{
    [PreserveSig] int GetSupportedProperties([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, out IPortableDeviceKeyCollection ppKeys);
    [PreserveSig] int GetPropertyAttributes([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, ref PropertyKey Key, out IPortableDeviceValues ppAttributes);
    [PreserveSig] int GetValues([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection? pKeys, out IPortableDeviceValues ppValues);
    [PreserveSig] int SetValues([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceValues pValues, out IPortableDeviceValues ppResults);
    [PreserveSig] int Delete([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection pKeys);
    [PreserveSig] int Cancel();
}

[ComImport, Guid("fd8878ac-d841-4d17-891c-e6829cdb6934"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceResources
{
    [PreserveSig] int GetSupportedResources([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, out IPortableDeviceKeyCollection ppKeys);
    [PreserveSig] int GetResourceAttributes([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, ref PropertyKey Key, out IPortableDeviceValues ppResourceAttributes);
    [PreserveSig] int GetStream([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, ref PropertyKey Key, uint dwMode, ref uint pdwOptimalBufferSize, out IStream ppStream);
    [PreserveSig] int Delete([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection pKeys);
    [PreserveSig] int Cancel();
    [PreserveSig] int CreateResource(IPortableDeviceValues pResourceAttributes, out IStream ppData, ref uint pdwOptimalWriteBufferSize, [MarshalAs(UnmanagedType.LPWStr)] out string ppszCookie);
}

[ComImport, Guid("89b2e422-4f1b-4316-bcef-a44afea83eb3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDevicePropVariantCollection
{
    [PreserveSig] int GetCount(out uint pcElems);
    [PreserveSig] int GetAt(uint dwIndex, out PropVariant pValue);
    [PreserveSig] int Add(ref PropVariant pValue);
    [PreserveSig] int GetType(out ushort pvt);
    [PreserveSig] int ChangeType(ushort vt);
    [PreserveSig] int Clear();
    [PreserveSig] int RemoveAt(uint dwIndex);
}

[ComImport, Guid("dada2357-e0ad-492e-98db-dd61c53ba353"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceKeyCollection
{
    [PreserveSig] int GetCount(out uint pcElems);
    [PreserveSig] int GetAt(uint dwIndex, out PropertyKey pKey);
    [PreserveSig] int Add(ref PropertyKey Key);
    [PreserveSig] int Clear();
    [PreserveSig] int RemoveAt(uint dwIndex);
}

[ComImport, Guid("6848f6f2-3155-4f86-b6f5-263eeeab3143"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceValues
{
    [PreserveSig] int GetCount(out uint pcelt);
    [PreserveSig] int GetAt(uint index, out PropertyKey pKey, out PropVariant pValue);
    [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant pValue);
    [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pValue);
    [PreserveSig] int SetStringValue(ref PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] string Value);
    [PreserveSig] int GetStringValue(ref PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] out string pValue);
    [PreserveSig] int SetUnsignedIntegerValue(ref PropertyKey key, uint Value);
    [PreserveSig] int GetUnsignedIntegerValue(ref PropertyKey key, out uint pValue);
    [PreserveSig] int SetSignedIntegerValue(ref PropertyKey key, int Value);
    [PreserveSig] int GetSignedIntegerValue(ref PropertyKey key, out int pValue);
    [PreserveSig] int SetUnsignedLargeIntegerValue(ref PropertyKey key, ulong Value);
    [PreserveSig] int GetUnsignedLargeIntegerValue(ref PropertyKey key, out ulong pValue);
    [PreserveSig] int SetSignedLargeIntegerValue(ref PropertyKey key, long Value);
    [PreserveSig] int GetSignedLargeIntegerValue(ref PropertyKey key, out long pValue);
    [PreserveSig] int SetFloatValue(ref PropertyKey key, float Value);
    [PreserveSig] int GetFloatValue(ref PropertyKey key, out float pValue);
    [PreserveSig] int SetErrorValue(ref PropertyKey key, int Value);
    [PreserveSig] int GetErrorValue(ref PropertyKey key, out int pValue);
    [PreserveSig] int SetKeyValue(ref PropertyKey key, ref PropertyKey Value);
    [PreserveSig] int GetKeyValue(ref PropertyKey key, out PropertyKey pValue);
    [PreserveSig] int SetBoolValue(ref PropertyKey key, [MarshalAs(UnmanagedType.Bool)] bool Value);
    [PreserveSig] int GetBoolValue(ref PropertyKey key, [MarshalAs(UnmanagedType.Bool)] out bool pValue);
    [PreserveSig] int SetIUnknownValue(ref PropertyKey key, [MarshalAs(UnmanagedType.IUnknown)] object pValue);
    [PreserveSig] int GetIUnknownValue(ref PropertyKey key, [MarshalAs(UnmanagedType.IUnknown)] out object pValue);
    [PreserveSig] int SetGuidValue(ref PropertyKey key, ref Guid Value);
    [PreserveSig] int GetGuidValue(ref PropertyKey key, out Guid pValue);
    [PreserveSig] int SetBufferValue(ref PropertyKey key, byte[] pValue, uint cbValue);
    [PreserveSig] int GetBufferValue(ref PropertyKey key, out IntPtr ppValue, out uint pcbValue);
    [PreserveSig] int SetIPortableDeviceValuesValue(ref PropertyKey key, IPortableDeviceValues pValue);
    [PreserveSig] int GetIPortableDeviceValuesValue(ref PropertyKey key, out IPortableDeviceValues ppValue);
    [PreserveSig] int SetIPortableDevicePropVariantCollectionValue(ref PropertyKey key, IntPtr pValue);
    [PreserveSig] int GetIPortableDevicePropVariantCollectionValue(ref PropertyKey key, out IntPtr ppValue);
    [PreserveSig] int SetIPortableDeviceKeyCollectionValue(ref PropertyKey key, IPortableDeviceKeyCollection pValue);
    [PreserveSig] int GetIPortableDeviceKeyCollectionValue(ref PropertyKey key, out IPortableDeviceKeyCollection ppValue);
    [PreserveSig] int SetIPortableDeviceValuesCollectionValue(ref PropertyKey key, IntPtr pValue);
    [PreserveSig] int GetIPortableDeviceValuesCollectionValue(ref PropertyKey key, out IntPtr ppValue);
    [PreserveSig] int RemoveValue(ref PropertyKey key);
    [PreserveSig] int CopyValuesFromPropertyStore(IntPtr pStore);
    [PreserveSig] int CopyValuesToPropertyStore(IntPtr pStore);
    [PreserveSig] int Clear();
}

#endregion
