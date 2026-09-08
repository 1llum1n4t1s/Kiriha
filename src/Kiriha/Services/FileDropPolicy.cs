using System.Buffers.Binary;
using Avalonia.Input;

namespace Kiriha.Services;

/// <summary>ドラッグ元の許可と希望、修飾キーからファイル操作を一つ選ぶ。</summary>
internal static class FileDropPolicy
{
    internal const DragDropEffects AllEffects = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link;
    private static readonly DataFormat<byte[]> PreferredEffectFormat =
        DataFormat.CreateBytesPlatformFormat("Preferred DropEffect");

    public static DragDropEffects GetPreferredEffect(IDataTransfer transfer)
    {
        try
        {
            var value = transfer.TryGetValue(PreferredEffectFormat);
            return value is { Length: >= 4 }
                ? (DragDropEffects)BinaryPrimitives.ReadUInt32LittleEndian(value) & AllEffects
                : DragDropEffects.None;
        }
        catch
        {
            // 外部のデータ提供元が任意形式を取得できなくても、許可された操作から選べる。
            return DragDropEffects.None;
        }
    }

    public static DragDropEffects Resolve(
        KeyModifiers modifiers,
        DragDropEffects defaultEffect,
        DragDropEffects allowedEffects,
        DragDropEffects preferredEffect = DragDropEffects.None)
    {
        var requested = modifiers.HasFlag(KeyModifiers.Alt)
                        || modifiers.HasFlag(KeyModifiers.Control | KeyModifiers.Shift)
            ? DragDropEffects.Link
            : modifiers.HasFlag(KeyModifiers.Control)
                ? DragDropEffects.Copy
                : modifiers.HasFlag(KeyModifiers.Shift)
                    ? DragDropEffects.Move
                    : DragDropEffects.None;
        if (requested != DragDropEffects.None)
        {
            // 明示した操作が禁止されている場合は、別の操作へすり替えない。
            return requested & allowedEffects;
        }

        var preferred = preferredEffect & allowedEffects & AllEffects;
        if (preferred != DragDropEffects.None)
        {
            allowedEffects = preferred;
        }

        if ((defaultEffect & allowedEffects) != 0)
        {
            return defaultEffect;
        }

        // 同一ドライブでも、スタートメニュー等が Link だけを許すなら移動を返さない。
        return allowedEffects.HasFlag(DragDropEffects.Copy)
            ? DragDropEffects.Copy
            : allowedEffects.HasFlag(DragDropEffects.Move)
                ? DragDropEffects.Move
                : allowedEffects.HasFlag(DragDropEffects.Link)
                    ? DragDropEffects.Link
                    : DragDropEffects.None;
    }
}
