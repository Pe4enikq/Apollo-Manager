using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Walkman.OpenMgIcvWorker;

/// <summary>
/// Clean-room 32-bit (x86) Windows out-of-process COM &amp; SCSI 0xA3/0xA4 bridge for Sony OpenMG 0x0001 Hardware ICV commits.
/// Zero Sony binaries are bundled; this process activates pre-installed host COM classes
/// (CLSID_OmgHdwmAuth / CLSID_OmgPfFactory / CLSID_OmgPfUtil / CLSID_OmgEkbMan) via CoCreateInstance
/// only when the user already has Sony OpenMG Secure Module (hdwmcom.dll) installed.
/// </summary>
internal static class Program
{
    private static readonly string DefaultHostRuntimePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        "Common Files",
        "Sony Shared",
        "OpenMG",
        "hdwmcom.dll");

    [STAThread]
    public static int Main(string[] args)
    {
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.InputEncoding = utf8NoBom;
        Console.OutputEncoding = utf8NoBom;

        if (args.Length > 0 && string.Equals(args[0], "--probe", StringComparison.OrdinalIgnoreCase))
        {
            bool isWin = OperatingSystem.IsWindows();
            bool is32Bit = IntPtr.Size == 4;
            bool hasDll = isWin && File.Exists(DefaultHostRuntimePath);
            var probe = new WorkerProbeResponseDto
            {
                Success = isWin && is32Bit && hasDll,
                IsWindows = isWin,
                Is32Bit = is32Bit,
                HostRuntimePath = DefaultHostRuntimePath,
                HostRuntimePresent = hasDll
            };
            Console.WriteLine(JsonSerializer.Serialize(probe, WorkerJsonContext.Default.WorkerProbeResponseDto));
            return (isWin && is32Bit && hasDll) ? 0 : 2;
        }

        if (!OperatingSystem.IsWindows())
        {
            WriteFailure("OpenMG ICV COM bridge is only supported on Windows.");
            return 1;
        }

        if (IntPtr.Size != 4)
        {
            WriteFailure("Walkman.OpenMgIcvWorker must execute as a 32-bit (x86) process to load 32-bit hdwmcom.dll.");
            return 1;
        }

        if (!File.Exists(DefaultHostRuntimePath))
        {
            WriteFailure($"Host Sony OpenMG Secure Module (hdwmcom.dll) not found at '{DefaultHostRuntimePath}'.");
            return 1;
        }

        try
        {
            string stdinJson = Console.In.ReadToEnd().TrimStart('\uFEFF').Trim();
            if (string.IsNullOrWhiteSpace(stdinJson))
            {
                WriteFailure("Empty JSON request on stdin.");
                return 1;
            }

            var req = JsonSerializer.Deserialize(stdinJson, WorkerJsonContext.Default.WorkerCommitRequestDto);
            if (req is null || string.IsNullOrWhiteSpace(req.VolumeRootPath))
            {
                WriteFailure("Invalid commit request: VolumeRootPath is required.");
                return 1;
            }

            var result = OpenMgComSession.ExecuteCommit(req);
            Console.WriteLine(JsonSerializer.Serialize(result, WorkerJsonContext.Default.WorkerCommitResponseDto));
            return result.Success ? 0 : 1;
        }
        catch (Exception ex)
        {
            WriteFailure($"OpenMG ICV worker error: {ex.Message}");
            return 1;
        }
    }

    private static void WriteFailure(string message)
    {
        var resp = new WorkerCommitResponseDto
        {
            Success = false,
            ErrorMessage = message
        };
        Console.WriteLine(JsonSerializer.Serialize(resp, WorkerJsonContext.Default.WorkerCommitResponseDto));
    }
}

[JsonSerializable(typeof(WorkerProbeResponseDto))]
[JsonSerializable(typeof(WorkerCommitRequestDto))]
[JsonSerializable(typeof(WorkerCommitResponseDto))]
internal sealed partial class WorkerJsonContext : JsonSerializerContext
{
}

internal sealed class WorkerProbeResponseDto
{
    public bool Success { get; set; }
    public bool IsWindows { get; set; }
    public bool Is32Bit { get; set; }
    public string HostRuntimePath { get; set; } = string.Empty;
    public bool HostRuntimePresent { get; set; }
}

internal sealed class WorkerCommitRequestDto
{
    public string VolumeRootPath { get; set; } = string.Empty;
    public int[]? DeleteTrackIds { get; set; }
    public WorkerMintRequestDto[]? MintRequests { get; set; }
}

internal sealed class WorkerMintRequestDto
{
    public int TrackId { get; set; }
    public string ContentIdBase64 { get; set; } = string.Empty;
    public string PlaintextKeyBase64 { get; set; } = string.Empty;
}

internal sealed class WorkerCommitResponseDto
{
    public bool Success { get; set; }
    public string? UpdatedMaclist0Base64 { get; set; }
    public string? UpdatedIcv168Base64 { get; set; }
    public WorkerSlotDto[]? MintedSlots { get; set; }
    public string? ErrorMessage { get; set; }
}

internal sealed class WorkerSlotDto
{
    public int TrackId { get; set; }
    public string UlinfBase64 { get; set; } = string.Empty;
    public string? BklsiBase64 { get; set; }
    public string? OlinfBase64 { get; set; }
    public string ContentIdBase64 { get; set; } = string.Empty;
    public string IvBase64 { get; set; } = string.Empty;
    public string MaclistEntryBase64 { get; set; } = string.Empty;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal unsafe struct OmgHdwmMacList
{
    public uint Index;               // +0x0000: 0..15 (0 = MACLIST0.DAT)
    public fixed byte Data[32768];   // +0x0004: 4096 * 8-byte MAC entries
    public uint EntryCount;          // +0x8004: 0x1000 (4096) for step3a; 0 for step3b
}

internal static unsafe class OpenMgComSession
{
    // Verified CLSIDs / IIDs from RE_WIP_11_OpenMG_COM_Vtable_And_SlotMinting_Spec.md
    private static readonly Guid ClsidOmgHdwmAuth = new("0A0140D2-AF25-40DB-B2DB-313FDF6ECC48");
    private static readonly Guid IidIOmgHdwmAuth = new("594C9C4D-B1D2-48DB-A23A-E08763C6801D");
    private static readonly Guid IidIOmgHdwmSac3 = new("75538E4B-1508-4AD3-B2F6-C953EB5FBAC2");

    private static readonly Guid ClsidOmgPfFactory = new("3B158650-D9FD-4ABF-9B87-0D762113274F");
    private static readonly Guid IidIOmgPfFactory = new("B2E4B966-4E5A-4488-9DFB-F5A2A4E6CDA2");
    private static readonly Guid IidIOmgPf = new("0344CA21-9F4B-4D3B-8DD5-F6DD7CD81463");
    private static readonly Guid ClsidOmgPfUtil = new("BBAA51A9-D87F-40E5-A74E-CB0F763B1EA6");
    private static readonly Guid IidIOmgPfUtil = new("2C81121E-4AB8-445B-8372-AC2246E8DBE9");

    private static readonly Guid ClsidOmgEkbMan = new("F5FBAF04-FD33-4492-A889-6734076B2339");
    private static readonly Guid IidIOmgEkbMan = new("89888E52-FE7F-4FF3-97BF-FDEB7F364E27");

    private const uint ClsctxInprocServer = 0x1;
    private const int MaclistSize = 32768;
    private const int IcvSize = 168;
    private const int DevEkbBufferSize = 0x418;

    public static WorkerCommitResponseDto ExecuteCommit(WorkerCommitRequestDto request)
    {
        string? root = Path.GetPathRoot(Path.GetFullPath(request.VolumeRootPath));
        if (string.IsNullOrWhiteSpace(root) || root.Length < 2 || root[1] != ':')
        {
            return new WorkerCommitResponseDto { Success = false, ErrorMessage = $"Invalid volume root '{request.VolumeRootPath}'." };
        }

        if (sizeof(OmgHdwmMacList) != 0x8008)
        {
            return new WorkerCommitResponseDto { Success = false, ErrorMessage = $"Unexpected OmgHdwmMacList struct size {sizeof(OmgHdwmMacList)} (expected 0x8008)." };
        }

        nint authPtr = nint.Zero;
        nint sacPtr = nint.Zero;
        nint pfFactoryPtr = nint.Zero;
        nint pfUtilPtr = nint.Zero;
        nint volumeHandle = nint.Zero;
        var createdTempCids = new List<byte[]>();

        try
        {
            Guid clsidAuth = ClsidOmgHdwmAuth;
            Guid iidAuth = IidIOmgHdwmAuth;
            int hr = CoCreateInstance(ref clsidAuth, nint.Zero, ClsctxInprocServer, ref iidAuth, out authPtr);
            if (hr < 0 || authPtr == nint.Zero)
            {
                return new WorkerCommitResponseDto
                {
                    Success = false,
                    ErrorMessage = $"Failed to activate host COM class CLSID_OmgHdwmAuth (HRESULT 0x{hr:X8}). Ensure Sony OpenMG Secure Module is registered."
                };
            }

            string volumeDevicePath = $@"\\.\{char.ToUpperInvariant(root[0])}:";
            volumeHandle = WorkerScsiClient.OpenVolume(volumeDevicePath);
            if (volumeHandle == nint.Zero || volumeHandle == new nint(-1))
            {
                int err = Marshal.GetLastWin32Error();
                return new WorkerCommitResponseDto
                {
                    Success = false,
                    ErrorMessage = $"Could not open volume handle '{volumeDevicePath}' for SCSI pass-through (Win32 error {err}; administrator rights may be required)."
                };
            }

            // Step 1: IOmgHdwmAuth::step1 (vtable slot 3) -> two 8-byte outputs (hostId8, hostChal8)
            byte[] hostId8 = new byte[8];
            byte[] hostChal8 = new byte[8];
            nint* authVtbl = *(nint**)authPtr;
            var step1Fn = (delegate* unmanaged[Stdcall]<nint, byte*, byte*, int>)authVtbl[3];
            fixed (byte* pHostId = hostId8, pHostChal = hostChal8)
            {
                hr = step1Fn(authPtr, pHostId, pHostChal);
            }
            if (hr < 0)
            {
                return new WorkerCommitResponseDto { Success = false, ErrorMessage = $"IOmgHdwmAuth::step1 failed (HRESULT 0x{hr:X8})." };
            }

            // SCSI Auth 1 (0xA3 / 0x30): 00 12 00 00 || hostId8 || hostChal8 (20 B)
            byte[] auth1Payload = new byte[20];
            auth1Payload[0] = 0x00;
            auth1Payload[1] = 0x12;
            hostId8.CopyTo(auth1Payload.AsSpan(4, 8));
            hostChal8.CopyTo(auth1Payload.AsSpan(12, 8));
            if (!WorkerScsiClient.Execute(volumeHandle, [0xA3, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xBC, 0x00, 0x14, 0x30, 0x00], 0x00, auth1Payload))
            {
                return new WorkerCommitResponseDto { Success = false, ErrorMessage = "SCSI CM-AAD Auth 1 (0xA3/0x30) failed on Walkman device." };
            }

            // SCSI Auth 2 (0xA4 / 0x31) -> 1084 bytes
            byte[] auth2Resp = new byte[1084];
            if (!WorkerScsiClient.Execute(volumeHandle, [0xA4, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xBC, 0x04, 0x3C, 0x31, 0x00], 0x01, auth2Resp))
            {
                return new WorkerCommitResponseDto { Success = false, ErrorMessage = "SCSI CM-AAD Auth 2 (0xA4/0x31) failed on Walkman device." };
            }

            // Step 2: IOmgHdwmAuth::step2 (vtable slot 4) -> host auth response (8B) + CoTaskMem host EKB
            byte[] devEkb1048 = new byte[DevEkbBufferSize];
            uint ekbBlocks = BinaryPrimitives.ReadUInt32BigEndian(auth2Resp.AsSpan(0x2C, 4));
            int devEkbCopyLen = (int)Math.Min((ekbBlocks + 1UL) * 16UL, 1040UL);
            if (0x2C + devEkbCopyLen <= auth2Resp.Length)
            {
                auth2Resp.AsSpan(0x2C, devEkbCopyLen).CopyTo(devEkb1048);
            }

            byte[] outResp8 = new byte[8];
            nint pHostEkb = nint.Zero;
            uint hostEkbLen = 0;
            byte[] auth3Payload = new byte[1052];
            var step2Fn = (delegate* unmanaged[Stdcall]<nint, byte*, byte*, byte*, byte*, byte*, uint, byte*, nint*, uint*, int>)authVtbl[4];
            try
            {
                fixed (byte* pA2 = auth2Resp, pDevEkb = devEkb1048, pResp8 = outResp8)
                {
                    hr = step2Fn(
                        authPtr,
                        pA2 + 0x04, // inDvId16
                        pA2 + 0x14, // inDevChal1_8
                        pA2 + 0x1C, // inDevChal2_8
                        pA2 + 0x24, // inDevToken8
                        pDevEkb,
                        (uint)DevEkbBufferSize,
                        pResp8,
                        &pHostEkb,
                        &hostEkbLen);
                }
                if (hr < 0)
                {
                    return new WorkerCommitResponseDto { Success = false, ErrorMessage = $"IOmgHdwmAuth::step2 failed (HRESULT 0x{hr:X8})." };
                }

                auth3Payload[0] = 0x04;
                auth3Payload[1] = 0x1A;
                outResp8.CopyTo(auth3Payload.AsSpan(4, 8));
                int copyLen = (int)Math.Min(hostEkbLen, 1040u);
                if (pHostEkb != nint.Zero && copyLen > 0)
                {
                    Marshal.Copy(pHostEkb, auth3Payload, 12, copyLen);
                }
            }
            finally
            {
                if (pHostEkb != nint.Zero)
                {
                    Marshal.FreeCoTaskMem(pHostEkb);
                }
            }

            // SCSI Auth 3 (0xA3 / 0x32)
            if (!WorkerScsiClient.Execute(volumeHandle, [0xA3, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xBC, 0x04, 0x1C, 0x32, 0x00], 0x00, auth3Payload))
            {
                return new WorkerCommitResponseDto { Success = false, ErrorMessage = "SCSI CM-AAD Auth 3 (0xA3/0x32) failed on Walkman device." };
            }

            // Read Hardware ICV (0xA4 / 0x33)
            byte[] readIcvResp = new byte[1028];
            if (!WorkerScsiClient.Execute(volumeHandle, [0xA4, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xBC, 0x04, 0x04, 0x33, 0x00], 0x01, readIcvResp))
            {
                return new WorkerCommitResponseDto { Success = false, ErrorMessage = "SCSI Read Hardware ICV (0xA4/0x33) failed." };
            }

            byte[] currentIcv = readIcvResp.AsSpan(4, IcvSize).ToArray();
            string omgDir = Path.Combine(request.VolumeRootPath, "OMGAUDIO");
            Directory.CreateDirectory(omgDir);
            string maclistPath = Path.Combine(omgDir, "MACLIST0.DAT");
            string maclistBak = Path.Combine(omgDir, "MACLIST0.BAK");

            bool encKeyAllZero = IsAllZero(currentIcv.AsSpan(0x10, 16));
            bool umacsAllZero = IsAllZero(currentIcv.AsSpan(0x20, 128));
            bool maclistExists = File.Exists(maclistPath);
            bool isFreshDevice = encKeyAllZero || umacsAllZero || !maclistExists;

            Guid iidSac3 = IidIOmgHdwmSac3;
            OmgHdwmMacList macListStruct = default;
            macListStruct.Index = 0;

            if (!isFreshDevice)
            {
                // Step 3a (initialized device): populate 32,768B MACLIST0.DAT with EntryCount = 0x1000
                byte[] maclistBytes = File.ReadAllBytes(maclistPath);
                CopyIntoMacListStruct(maclistBytes, ref macListStruct, entryCount: 0x1000u);

                ushort failedIdx = 0;
                var step3aFn = (delegate* unmanaged[Stdcall]<nint, byte*, OmgHdwmMacList*, ushort, Guid*, nint*, ushort*, int>)authVtbl[5];
                fixed (byte* pIcv = currentIcv)
                {
                    hr = step3aFn(authPtr, pIcv, &macListStruct, 1, &iidSac3, &sacPtr, &failedIdx);
                }

                // Retry once with MACLIST0.BAK on UMAC mismatch (matching Frank.dll recovery behavior)
                if ((hr < 0 || sacPtr == nint.Zero) && File.Exists(maclistBak))
                {
                    byte[] bakBytes = File.ReadAllBytes(maclistBak);
                    CopyIntoMacListStruct(bakBytes, ref macListStruct, entryCount: 0x1000u);
                    failedIdx = 0;
                    fixed (byte* pIcv = currentIcv)
                    {
                        hr = step3aFn(authPtr, pIcv, &macListStruct, 1, &iidSac3, &sacPtr, &failedIdx);
                    }
                }

                if (hr < 0 || sacPtr == nint.Zero)
                {
                    return new WorkerCommitResponseDto
                    {
                        Success = false,
                        ErrorMessage = $"IOmgHdwmAuth::step3a failed (HRESULT 0x{hr:X8}, failedMacListIdx={failedIdx})."
                    };
                }
            }
            else
            {
                // Step 3b (freshly formatted / uninitialized device): EntryCount MUST be 0
                macListStruct.EntryCount = 0;
                var step3bFn = (delegate* unmanaged[Stdcall]<nint, byte*, OmgHdwmMacList*, ushort, Guid*, nint*, int>)authVtbl[6];
                fixed (byte* pIcv = currentIcv)
                {
                    hr = step3bFn(authPtr, pIcv, &macListStruct, 1, &iidSac3, &sacPtr);
                }

                if (hr < 0 || sacPtr == nint.Zero)
                {
                    return new WorkerCommitResponseDto
                    {
                        Success = false,
                        ErrorMessage = $"IOmgHdwmAuth::step3b (fresh device init) failed (HRESULT 0x{hr:X8})."
                    };
                }
            }

            nint* sacVtbl = *(nint**)sacPtr;
            var mintedSlots = new List<WorkerSlotDto>();

            // Permanent slot deletions (IOmgHdwmSac3::deleteTracks, slot 4)
            if (request.DeleteTrackIds is { Length: > 0 })
            {
                ushort[] delIds = new ushort[request.DeleteTrackIds.Length];
                for (int i = 0; i < request.DeleteTrackIds.Length; i++)
                {
                    int tid = request.DeleteTrackIds[i];
                    if (tid < 1 || tid > 0xFFFF)
                    {
                        return new WorkerCommitResponseDto { Success = false, ErrorMessage = $"Invalid delete TrackId {tid} (must be 1..65535)." };
                    }
                    delIds[i] = (ushort)tid;
                }

                // ABI quirk: hdwmcom.dll requires non-null writable nint[] for arg1 and zeroes arg1[0]
                nint[] dummyCidPtrs = new nint[delIds.Length];
                var delFn = (delegate* unmanaged[Stdcall]<nint, ushort*, nint*, ushort, int>)sacVtbl[4];
                fixed (ushort* pDel = delIds)
                fixed (nint* pDummy = dummyCidPtrs)
                {
                    hr = delFn(sacPtr, pDel, pDummy, (ushort)delIds.Length);
                }
                if (hr < 0)
                {
                    return new WorkerCommitResponseDto { Success = false, ErrorMessage = $"IOmgHdwmSac3::deleteTracks failed (HRESULT 0x{hr:X8})." };
                }
            }

            // Mint requested slots cleanly via pfcom.dll (createNewPf -> getCid -> checkOut -> deletePf in finally)
            if (request.MintRequests is { Length: > 0 })
            {
                Guid clsidPfFactory = ClsidOmgPfFactory;
                Guid iidPfFactory = IidIOmgPfFactory;
                hr = CoCreateInstance(ref clsidPfFactory, nint.Zero, ClsctxInprocServer, ref iidPfFactory, out pfFactoryPtr);
                if (hr < 0 || pfFactoryPtr == nint.Zero)
                {
                    return new WorkerCommitResponseDto { Success = false, ErrorMessage = $"Failed to activate CLSID_OmgPfFactory (HRESULT 0x{hr:X8})." };
                }

                Guid clsidPfUtil = ClsidOmgPfUtil;
                Guid iidPfUtil = IidIOmgPfUtil;
                hr = CoCreateInstance(ref clsidPfUtil, nint.Zero, ClsctxInprocServer, ref iidPfUtil, out pfUtilPtr);
                if (hr < 0 || pfUtilPtr == nint.Zero)
                {
                    return new WorkerCommitResponseDto { Success = false, ErrorMessage = $"Failed to activate CLSID_OmgPfUtil (HRESULT 0x{hr:X8})." };
                }

                nint* pfFactoryVtbl = *(nint**)pfFactoryPtr;
                var createNewPfFn = (delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)pfFactoryVtbl[6];
                var checkOutFn = (delegate* unmanaged[Stdcall]<nint, byte*, ushort, nint*, uint*, nint*, uint*, int>)sacVtbl[5];
                Guid iidPf = IidIOmgPf;

                foreach (var mint in request.MintRequests)
                {
                    if (mint.TrackId < 1 || mint.TrackId > 0xFFFF)
                    {
                        return new WorkerCommitResponseDto { Success = false, ErrorMessage = $"Invalid mint TrackId {mint.TrackId} (must be 1..65535)." };
                    }

                    nint pfPtr = nint.Zero;
                    byte[] cid20 = new byte[20];
                    try
                    {
                        hr = createNewPfFn(pfFactoryPtr, 1, &iidPf, &pfPtr);
                        if (hr < 0 || pfPtr == nint.Zero)
                        {
                            return new WorkerCommitResponseDto { Success = false, ErrorMessage = $"IOmgPfFactory::createNewPf failed for track #{mint.TrackId} (HRESULT 0x{hr:X8})." };
                        }

                        nint* pfVtbl = *(nint**)pfPtr;
                        var getCidFn = (delegate* unmanaged[Stdcall]<nint, byte*, int>)pfVtbl[3];
                        fixed (byte* pCid = cid20)
                        {
                            hr = getCidFn(pfPtr, pCid);
                        }
                        if (hr < 0)
                        {
                            return new WorkerCommitResponseDto { Success = false, ErrorMessage = $"IOmgPf::getCid failed for track #{mint.TrackId} (HRESULT 0x{hr:X8})." };
                        }

                        createdTempCids.Add(cid20);
                    }
                    finally
                    {
                        if (pfPtr != nint.Zero)
                        {
                            Marshal.Release(pfPtr);
                        }
                    }

                    nint pULicense = nint.Zero;
                    uint ulLen = 0;
                    nint pKeyRing = nint.Zero;
                    uint krLen = 0;
                    byte[] ulinf240 = new byte[240];
                    try
                    {
                        fixed (byte* pCid = cid20)
                        {
                            hr = checkOutFn(sacPtr, pCid, (ushort)mint.TrackId, &pULicense, &ulLen, &pKeyRing, &krLen);
                        }
                        if (hr < 0)
                        {
                            return new WorkerCommitResponseDto { Success = false, ErrorMessage = $"IOmgHdwmSac3::checkOut failed for track #{mint.TrackId} (HRESULT 0x{hr:X8})." };
                        }

                        if (pKeyRing == nint.Zero || pULicense == nint.Zero || krLen != 64 || ulLen != 176)
                        {
                            return new WorkerCommitResponseDto
                            {
                                Success = false,
                                ErrorMessage = $"Unexpected checkOut buffer lengths for track #{mint.TrackId}: KeyRing={krLen} (expected 64), ULicense={ulLen} (expected 176)."
                            };
                        }

                        Marshal.Copy(pKeyRing, ulinf240, 0, 64);
                        Marshal.Copy(pULicense, ulinf240, 64, 176);
                    }
                    finally
                    {
                        if (pKeyRing != nint.Zero) Marshal.FreeCoTaskMem(pKeyRing);
                        if (pULicense != nint.Zero) Marshal.FreeCoTaskMem(pULicense);
                    }

                    byte[] iv8 = RandomNumberGenerator.GetBytes(8);
                    mintedSlots.Add(new WorkerSlotDto
                    {
                        TrackId = mint.TrackId,
                        UlinfBase64 = Convert.ToBase64String(ulinf240),
                        ContentIdBase64 = Convert.ToBase64String(cid20),
                        IvBase64 = Convert.ToBase64String(iv8),
                        MaclistEntryBase64 = string.Empty
                    });
                }
            }

            // Retrieve updated 168-byte ICV & 0x8008-byte OmgHdwmMacList array via single getIcvMacList call (slot 3)
            byte[] updatedIcv = new byte[IcvSize];
            byte[] updatedMaclist = new byte[MaclistSize];
            nint ppMacLists = nint.Zero;
            ushort outCount = 0;
            var getIcvMacFn = (delegate* unmanaged[Stdcall]<nint, byte*, nint*, ushort*, int>)sacVtbl[3];
            try
            {
                fixed (byte* pNewIcv = updatedIcv)
                {
                    hr = getIcvMacFn(sacPtr, pNewIcv, &ppMacLists, &outCount);
                }
                if (hr < 0 || ppMacLists == nint.Zero || outCount < 1)
                {
                    return new WorkerCommitResponseDto
                    {
                        Success = false,
                        ErrorMessage = $"IOmgHdwmSac3::getIcvMacList failed (HRESULT 0x{hr:X8}, count={outCount})."
                    };
                }

                OmgHdwmMacList* firstList = (OmgHdwmMacList*)ppMacLists;
                new ReadOnlySpan<byte>(firstList->Data, MaclistSize).CopyTo(updatedMaclist);
            }
            finally
            {
                if (ppMacLists != nint.Zero)
                {
                    Marshal.FreeCoTaskMem(ppMacLists);
                }
            }

            // Populate each minted slot's signed 8-byte MACLIST0 entry
            foreach (var slot in mintedSlots)
            {
                int off = (slot.TrackId - 1) * 8;
                if (off >= 0 && off + 8 <= updatedMaclist.Length)
                {
                    slot.MaclistEntryBase64 = Convert.ToBase64String(updatedMaclist.AsSpan(off, 8));
                }
            }

            // Ensure OMGAUDIO\{boundEkb:X8}.DAT exists (export from host omgmisc.dll!IOmgEkbMan on fresh devices)
            uint boundEkb = BinaryPrimitives.ReadUInt32BigEndian(updatedIcv.AsSpan(0x0C, 4));
            if (boundEkb != 0)
            {
                string ekbFilePath = Path.Combine(omgDir, $"{boundEkb:X8}.DAT");
                if (!File.Exists(ekbFilePath))
                {
                    string? ekbErr = TryExportHostEkbToFile(boundEkb, ekbFilePath);
                    if (ekbErr is not null)
                    {
                        return new WorkerCommitResponseDto { Success = false, ErrorMessage = ekbErr };
                    }
                }
            }

            // SonicStage commit sequence: backup MACLIST0.DAT -> MACLIST0.BAK, atomic write MACLIST0.DAT, then SCSI Write ICV (0xA3/0x34)
            if (File.Exists(maclistPath))
            {
                File.Copy(maclistPath, maclistBak, overwrite: true);
            }

            string maclistTmp = Path.Combine(omgDir, "MACLIST0.TMP");
            using (var fs = new FileStream(maclistTmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(updatedMaclist, 0, updatedMaclist.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(maclistTmp, maclistPath, overwrite: true);

            byte[] writeIcvPayload = new byte[1028];
            writeIcvPayload[0] = 0x04;
            writeIcvPayload[1] = 0x02;
            updatedIcv.CopyTo(writeIcvPayload.AsSpan(4, IcvSize));
            if (!WorkerScsiClient.Execute(volumeHandle, [0xA3, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xBC, 0x04, 0x04, 0x34, 0x00], 0x00, writeIcvPayload))
            {
                if (File.Exists(maclistBak))
                {
                    File.Copy(maclistBak, maclistPath, overwrite: true);
                }
                return new WorkerCommitResponseDto { Success = false, ErrorMessage = "SCSI Write Hardware ICV (0xA3/0x34) failed; MACLIST0.DAT restored from backup." };
            }

            return new WorkerCommitResponseDto
            {
                Success = true,
                UpdatedMaclist0Base64 = Convert.ToBase64String(updatedMaclist),
                UpdatedIcv168Base64 = Convert.ToBase64String(updatedIcv),
                MintedSlots = mintedSlots.ToArray()
            };
        }
        finally
        {
            // Always clean up temporary PC .opf entries so zero SonicStage library clutter remains
            if (pfUtilPtr != nint.Zero && createdTempCids.Count > 0)
            {
                nint* pfUtilVtbl = *(nint**)pfUtilPtr;
                var deletePfFn = (delegate* unmanaged[Stdcall]<nint, byte*, int>)pfUtilVtbl[6];
                foreach (byte[] cid in createdTempCids)
                {
                    try
                    {
                        fixed (byte* pCid = cid)
                        {
                            _ = deletePfFn(pfUtilPtr, pCid);
                        }
                    }
                    catch
                    {
                        // Best-effort cleanup
                    }
                }
            }

            if (volumeHandle != nint.Zero && volumeHandle != new nint(-1))
            {
                WorkerScsiClient.CloseVolume(volumeHandle);
            }
            if (pfUtilPtr != nint.Zero) Marshal.Release(pfUtilPtr);
            if (pfFactoryPtr != nint.Zero) Marshal.Release(pfFactoryPtr);
            if (sacPtr != nint.Zero) Marshal.Release(sacPtr);
            if (authPtr != nint.Zero) Marshal.Release(authPtr);
        }
    }

    private static string? TryExportHostEkbToFile(uint ekbVersion, string destPath)
    {
        nint ekbManPtr = nint.Zero;
        nint pEkbBody = nint.Zero;
        try
        {
            Guid clsid = ClsidOmgEkbMan;
            Guid iid = IidIOmgEkbMan;
            int hr = CoCreateInstance(ref clsid, nint.Zero, ClsctxInprocServer, ref iid, out ekbManPtr);
            if (hr < 0 || ekbManPtr == nint.Zero)
            {
                return $"Failed to activate CLSID_OmgEkbMan to export {ekbVersion:X8}.DAT (HRESULT 0x{hr:X8}).";
            }

            nint* vtbl = *(nint**)ekbManPtr;
            var initFn = (delegate* unmanaged[Stdcall]<nint, byte*, int>)vtbl[3];
            byte[] hddType = [0x68, 0x64, 0x64]; // "hdd"
            fixed (byte* pHdd = hddType)
            {
                hr = initFn(ekbManPtr, pHdd);
            }
            if (hr < 0)
            {
                return $"IOmgEkbMan::init(\"hdd\") failed (HRESULT 0x{hr:X8}).";
            }

            var getLocalImageFn = (delegate* unmanaged[Stdcall]<nint, uint, nint*, uint*, int>)vtbl[7];
            uint bodyLen = 0;
            hr = getLocalImageFn(ekbManPtr, ekbVersion, &pEkbBody, &bodyLen);
            if (hr < 0 || pEkbBody == nint.Zero || bodyLen == 0)
            {
                return $"IOmgEkbMan::getLocalImage(0x{ekbVersion:X8}) failed (HRESULT 0x{hr:X8}, len={bodyLen}).";
            }

            // 32-byte Sony wrapper header ("EKB " + 28 zero bytes) + raw EKB body (140 B -> 172 B total)
            byte[] fullFile = new byte[32 + bodyLen];
            fullFile[0] = (byte)'E';
            fullFile[1] = (byte)'K';
            fullFile[2] = (byte)'B';
            fullFile[3] = (byte)' ';
            Marshal.Copy(pEkbBody, fullFile, 32, (int)bodyLen);

            string tmpPath = destPath + ".TMP";
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(fullFile, 0, fullFile.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmpPath, destPath, overwrite: true);
            return null;
        }
        finally
        {
            if (pEkbBody != nint.Zero) Marshal.FreeCoTaskMem(pEkbBody);
            if (ekbManPtr != nint.Zero) Marshal.Release(ekbManPtr);
        }
    }

    private static void CopyIntoMacListStruct(byte[] source, ref OmgHdwmMacList dest, uint entryCount)
    {
        dest.Index = 0;
        dest.EntryCount = entryCount;
        fixed (byte* pDst = dest.Data)
        {
            var dstSpan = new Span<byte>(pDst, MaclistSize);
            dstSpan.Clear();
            int copyLen = Math.Min(source.Length, MaclistSize);
            source.AsSpan(0, copyLen).CopyTo(dstSpan);
        }
    }

    private static bool IsAllZero(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != 0) return false;
        }
        return true;
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out nint ppv);
}

internal static class WorkerScsiClient
{
    private const uint IoctlScsiPassThroughDirect = 0x0004D014u;
    private const uint GenericRead = 0x80000000u;
    private const uint GenericWrite = 0x40000000u;
    private const uint FileShareReadWrite = 0x00000003u;
    private const uint OpenExisting = 3u;

    public static nint OpenVolume(string volumeDevicePath) =>
        CreateFileW(volumeDevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);

    public static void CloseVolume(nint handle) => CloseHandle(handle);

    public static bool Execute(nint volumeHandle, ReadOnlySpan<byte> cdb12, byte dataDirection, byte[] dataBuffer)
    {
        const int sptSize = 44; // 32-bit x86 SCSI_PASS_THROUGH_DIRECT
        const int senseSize = 32;
        byte[] spt = new byte[sptSize + senseSize];

        GCHandle pinned = GCHandle.Alloc(dataBuffer, GCHandleType.Pinned);
        try
        {
            BinaryPrimitives.WriteUInt16LittleEndian(spt.AsSpan(0, 2), sptSize);
            spt[6] = (byte)cdb12.Length;
            spt[7] = senseSize;
            spt[8] = dataDirection;
            BinaryPrimitives.WriteUInt32LittleEndian(spt.AsSpan(12, 4), (uint)dataBuffer.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(spt.AsSpan(16, 4), 15u);
            BinaryPrimitives.WriteInt32LittleEndian(spt.AsSpan(20, 4), pinned.AddrOfPinnedObject().ToInt32());
            BinaryPrimitives.WriteUInt32LittleEndian(spt.AsSpan(24, 4), sptSize);
            cdb12.CopyTo(spt.AsSpan(28, cdb12.Length));

            bool ok = DeviceIoControl(volumeHandle, IoctlScsiPassThroughDirect, spt, (uint)spt.Length, spt, (uint)spt.Length, out _, 0);
            return ok && spt[2] == 0x00;
        }
        finally
        {
            pinned.Free();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, nint lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        nint hDevice, uint dwIoControlCode, byte[] lpInBuffer, uint nInBufferSize,
        byte[] lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, nint lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
