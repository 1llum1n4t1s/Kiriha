using System.Buffers.Binary;
using Avalonia.Input;

namespace Kiriha.Services;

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
            return DragDropEffects.None;
        }
    }

    public static DragDropEffects GetReportedEffect(DragDropEffects executed, DragDropEffects allowedEffects, bool ownDrag)
        => executed == DragDropEffects.Move && !ownDrag ? DragDropEffects.None : executed & allowedEffects;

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

        return allowedEffects.HasFlag(DragDropEffects.Copy)
            ? DragDropEffects.Copy
            : allowedEffects.HasFlag(DragDropEffects.Move)
                ? DragDropEffects.Move
                : allowedEffects.HasFlag(DragDropEffects.Link)
                    ? DragDropEffects.Link
                    : DragDropEffects.None;
    }
}
