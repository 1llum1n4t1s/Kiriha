using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Kiriha.Services;

/// <summary>自動実行するSetupの信頼・発行者・アプリ版・CPUを確認する。</summary>
internal static partial class SignedMigrationSetup
{
    internal static void Verify(string file, Version version, Architecture architecture)
    {
        VerifyTrust(file);
        // Authenticodeから署名証明書を取り出す代替APIはX509CertificateLoaderにはない。
#pragma warning disable SYSLIB0057
        using var signer = X509Certificate.CreateFromSignedFile(file);
#pragma warning restore SYSLIB0057
        if (signer.Subject != "CN=Open Source Developer Yuichiro Shinozaki, O=Open Source Developer, L=Tokyo, C=JP")
            throw new IOException("移行用Setupの発行者が一致しません。");
        var info = FileVersionInfo.GetVersionInfo(file);
        if (info.ProductName != "Kiriha.Setup") throw new IOException("移行用Setupの製品が一致しません。");
        if (info.FileMajorPart != version.Major || info.FileMinorPart != version.Minor || info.FileBuildPart != version.Build)
            throw new IOException("同じ版の移行用Setupがまだ配信されていません。");
        using var reader = new BinaryReader(File.OpenRead(file));
        if (reader.ReadUInt16() != 0x5a4d) throw new IOException("移行用SetupがPE形式ではありません。");
        reader.BaseStream.Position = 0x3c;
        reader.BaseStream.Position = reader.ReadInt32();
        var expected = architecture switch { Architecture.X64 => 0x8664, Architecture.Arm64 => 0xaa64, _ => throw new PlatformNotSupportedException() };
        if (reader.ReadUInt32() != 0x4550 || reader.ReadUInt16() != expected) throw new IOException("移行用SetupのCPUが一致しません。");
    }

    private static void VerifyTrust(string path)
    {
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = Marshal.StringToCoTaskMemUni(path) };
        var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        Marshal.StructureToPtr(file, filePointer, false);
        var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1, File = filePointer, StateAction = 1 };
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        try
        {
            var result = WinVerifyTrust(new nint(-1), ref action, ref data);
            if (result != 0) throw new IOException($"移行用Setupの署名を検証できません: 0x{result:X8}");
        }
        finally
        {
            data.StateAction = 2;
            _ = WinVerifyTrust(new nint(-1), ref action, ref data);
            Marshal.FreeHGlobal(filePointer);
            Marshal.FreeCoTaskMem(file.Path);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile { public uint Size; public nint Path; public nint Handle; public nint KnownSubject; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size; public nint Policy; public nint Sip; public uint UiChoice; public uint RevocationChecks;
        public uint UnionChoice; public nint File; public uint StateAction; public nint State; public nint Url;
        public uint ProviderFlags; public uint UiContext; public nint SignatureSettings;
    }
    [LibraryImport("wintrust.dll")]
    private static partial int WinVerifyTrust(nint window, ref Guid action, ref TrustData data);
}
