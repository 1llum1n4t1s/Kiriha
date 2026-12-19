using System.Runtime.InteropServices;

namespace Kiriha.Services;

/// <summary>
/// 「エクスプローラーが画面に出しているのと同じ文字列」を Windows から直接もらうサービス。
///
/// ドライブの表示名（ボリュームラベル無しの "ローカル ディスク (C:)"、Google ドライブのような
/// 仮想ドライブの独自名）と、容量の単位付き表記（"1.86 TB" / "180 GB"）はどちらも Windows が
/// 各言語ぶん持っている。自前で組み立てるとドライブ種別の訳語を 17 言語ぶん抱え込むうえ、
/// 有効数字の丸め方（180 GB / 0.98 TB）まで再現する必要が出るので、素直に本家の API へ委ねる。
/// </summary>
internal static partial class ShellDisplayService
{
    /// <summary>SHGFI_DISPLAYNAME。</summary>
    private const uint ShgfiDisplayName = 0x00000200;

    /// <summary>SHFILEINFOW の szDisplayName までのオフセット（hIcon + iIcon + dwAttributes）。</summary>
    private static readonly int DisplayNameOffset = nint.Size + 4 + 4;

    /// <summary>SHFILEINFOW 全体の大きさ（szDisplayName[260] + szTypeName[80]）。</summary>
    private static readonly int FileInfoSize = DisplayNameOffset + (260 * 2) + (80 * 2);

    [LibraryImport("shell32.dll", EntryPoint = "SHGetFileInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SHGetFileInfo(string path, uint fileAttributes, nint fileInfo, uint fileInfoSize, uint flags);

    [LibraryImport("shlwapi.dll", EntryPoint = "StrFormatByteSizeW")]
    private static partial nint StrFormatByteSize(long size, nint buffer, uint bufferChars);

    [LibraryImport("shlwapi.dll", EntryPoint = "SHLoadIndirectString", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHLoadIndirectString(string source, nint outBuffer, uint outBufferChars, nint reserved);

    /// <summary>SHGFI_TYPENAME。</summary>
    private const uint ShgfiTypeName = 0x00000400;

    /// <summary>SHGFI_USEFILEATTRIBUTES（実在しないパス・拡張子だけの名前でも種類情報を引く）。</summary>
    private const uint ShgfiUseFileAttributes = 0x00000010;

    /// <summary>FILE_ATTRIBUTE_NORMAL。</summary>
    private const uint FileAttributeNormal = 0x00000080;

    /// <summary>SHLoadIndirectString が書き込む文字数（終端含む）。</summary>
    private const int IndirectStringBufferChars = 1024;

    /// <summary>
    /// "@%SystemRoot%\system32\shell32.dll,-12345" のような間接文字列を、現在の表示言語の文字列へ解決する。
    /// 解決できなければ null（呼び出し側は次の候補へ進む）。
    /// </summary>
    internal static string? TryLoadIndirectString(string source)
    {
        if (string.IsNullOrEmpty(source))
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(IndirectStringBufferChars * 2);
        try
        {
            Marshal.WriteInt16(buffer, 0, 0);
            if (SHLoadIndirectString(source, buffer, IndirectStringBufferChars, 0) < 0)
            {
                return null;
            }

            var text = Marshal.PtrToStringUni(buffer);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception ex)
        {
            Logger.LogException($"間接文字列を解決できませんでした: {source}", ex);
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// 拡張子（".md" など）に対して Windows が返す種類名（"Markdown ファイル" など）。
    /// ファイルの実在は要らない。取得できなければ null。
    /// </summary>
    internal static string? TryGetTypeName(string extension)
    {
        if (string.IsNullOrEmpty(extension))
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(FileInfoSize);
        try
        {
            Marshal.Copy(new byte[FileInfoSize], 0, buffer, FileInfoSize);
            if (SHGetFileInfo(extension, FileAttributeNormal, buffer, (uint)FileInfoSize, ShgfiTypeName | ShgfiUseFileAttributes) == 0)
            {
                return null;
            }

            // szTypeName は szDisplayName[260] の直後。
            var name = Marshal.PtrToStringUni(buffer + DisplayNameOffset + (260 * 2));
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch (Exception ex)
        {
            Logger.LogException($"種類名の取得に失敗しました: {extension}", ex);
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// エクスプローラーと同じ表示名を返す
    /// （例: "ローカル ディスク (C:)" / "Windows (C:)" / "ドキュメント"）。
    /// 取得できなければ null を返すので、呼び出し側は従来の組み立てへ落とす。
    /// </summary>
    internal static string? TryGetDisplayName(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(FileInfoSize);
        try
        {
            if (SHGetFileInfo(path, 0, buffer, (uint)FileInfoSize, ShgfiDisplayName) == 0)
            {
                return null;
            }

            var name = Marshal.PtrToStringUni(buffer + DisplayNameOffset);
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch (Exception ex)
        {
            Logger.LogException($"表示名の取得に失敗しました: {path}", ex);
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// フォルダーの Explorer 表示名を返す。通常の列挙では、desktop.ini が有効になり得る
    /// ReadOnly / System フォルダーだけ Shell へ問い合わせ、一般フォルダーの大量列挙を軽く保つ。
    /// 属性を渡さないタブ・お気に入りでは 1 項目だけなので、そのまま Shell を正本にする。
    /// </summary>
    internal static string GetFolderDisplayName(
        string path,
        string fallbackName,
        FileAttributes? attributes = null)
    {
        // ドライブ直下は既存の「C:\」表記を保つ。PC のドライブ一覧は GetDriveLabel が
        // Shell のボリューム表示名を別途使っている。
        if (string.IsNullOrEmpty(path) || WindowsPathIdentity.IsRoot(path))
        {
            return fallbackName;
        }

        // desktop.ini の LocalizedResourceName / IconResource は、フォルダーに ReadOnly または
        // System 属性が付いているときだけ Explorer が解釈する。列挙で属性を取得済みなら、
        // それ以外の通常フォルダーに SHGetFileInfo を重ねない。
        if (attributes is { } value
            && (value & (FileAttributes.ReadOnly | FileAttributes.System)) == 0)
        {
            return fallbackName;
        }

        return TryGetDisplayName(path) ?? fallbackName;
    }

    /// <summary>
    /// エクスプローラーと同じ単位付きサイズ表記を返す（例: "1.86 TB" / "180 GB" / "4.88 KB"）。
    /// 失敗したときは Kiriha 自前の <see cref="Models.FileSystemEntry.FormatSize"/> へ落とす。
    /// </summary>
    internal static string FormatByteSize(long size)
    {
        // StrFormatByteSizeW の出力は最長でも十数文字。64 文字あれば足りる。
        const int BufferChars = 64;
        var buffer = Marshal.AllocHGlobal(BufferChars * 2);
        try
        {
            if (StrFormatByteSize(size, buffer, BufferChars) != 0
                && Marshal.PtrToStringUni(buffer) is { Length: > 0 } text)
            {
                return text;
            }
        }
        catch (Exception ex)
        {
            Logger.LogException($"サイズ表記の整形に失敗しました: {size}", ex);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return Models.FileSystemEntry.FormatSize(size);
    }
}
