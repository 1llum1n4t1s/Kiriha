namespace Kiriha.Models;

public enum SidebarMode
{
    QuickAccess,

    Tree,

    Bookmarks,
}

public static class SidebarModes
{
    public static SidebarMode Resolve(string? saved, bool legacyShowTree)
    {
        if (Enum.TryParse<SidebarMode>(saved, out var mode) && Enum.IsDefined(mode))
        {
            return mode;
        }

        return legacyShowTree ? SidebarMode.Tree : SidebarMode.QuickAccess;
    }
}
