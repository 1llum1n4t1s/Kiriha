using System.Reflection;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;
using static Kiriha.Tests.TestWait;

namespace Kiriha.Tests;

/// <summary><see cref="TabViewModel"/> の前面でないタブの動画と、認証が拒否された共有の項目ごとの読み込み。
/// ビットマップを作る経路は、描画基盤の無いこのプロジェクトでは扱わない。</summary>
[Collection(NetworkAuthenticationCollection.Name)]
public sealed class TabViewModelGalleryTests
{
    private static Task OnUiThread(Func<Task> body) => UiThread.Instance.Run(body);

    private static async Task<TabViewModel> OpenAsync(string root, ShellOptions? options = null)
    {
        var tab = new TabViewModel(root, options ?? new ShellOptions());
        await tab.NavigateToAsync(root, record: false);
        return tab;
    }

    private static FileSystemEntry Find(TabViewModel tab, string name) => tab.Entries.Single(entry => entry.Name == name);

    [Fact]
    public Task 前面でないタブでは動画を始めず前面へ戻ったときに始めること() => OnUiThread(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("gallery-background-video");
        temp.CreateFile("movie.mp4");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SuspendGalleryVideo();
            tab.ViewMode = ViewMode.Gallery;
            tab.SetPreviewEnabled(true);
            tab.ReloadGalleryPreview();

            Assert.False(tab.Video.IsVideoPreview);

            tab.ResumeGalleryVideo();

            Assert.True(tab.Video.IsVideoPreview);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 認証が拒否された共有はサムネイルもアイコンもコマも一度しか試さないこと() => OnUiThread(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("thumbnail-denied");
        temp.CreateFile("a.png");
        temp.CreateFile("b.mp4");
        var options = new ShellOptions { IconSet = FileIconSet.Windows };
        var tab = await OpenAsync(temp.Root, options);
        var originalRoot = NetworkAuthenticationError.IsLocalRoot;
        var originalRead = NetworkAuthenticationError.ReadAttributes;
        var attempts = 0;
        try
        {
            tab.ViewMode = ViewMode.LargeIcons;
            var image = Find(tab, "a.png");
            var video = Find(tab, "b.mp4");
            tab.SetThumbnailViewport(image, image, true);
            tab.SetThumbnailViewport(video, video, true);
            NetworkAuthenticationError.IsLocalRoot = _ => false;
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (path != image.FullPath && path != video.FullPath) return originalRead(path);
                Interlocked.Increment(ref attempts);
                throw new IOException("認証の拒否", unchecked((int)0x8007052E));
            };

            await tab.EnsureThumbnailAsync(image);
            await tab.EnsureThumbnailAsync(video);
            await tab.EnsureWindowsIconAsync(image);
            using var thumb = new ViewerThumb(video);
            await thumb.EnsureLoadedAsync();
            await thumb.EnsureLoadedAsync();

            Assert.Equal(1, Volatile.Read(ref attempts));
            Assert.False(image.IsThumbnailFinal);
            Assert.False(video.IsThumbnailFinal);
            Assert.Null(thumb.Thumbnail);
        }
        finally
        {
            NetworkAuthenticationError.ReadAttributes = originalRead;
            NetworkAuthenticationError.ClearDenial(temp.Root);
            NetworkAuthenticationError.IsLocalRoot = originalRoot;
            tab.Detach();
        }
    });

    [Fact]
    public void 認証を拒否した共有の印は別の共有やローカルの項目を止めないこと()
    {
        var scope = NewScope();
        using var temp = new TempDirectory("denied-scope");
        var share = $@"\\kiriha-test-{Guid.NewGuid():N}\share";
        var originalRead = NetworkAuthenticationError.ReadAttributes;
        try
        {
            NetworkAuthenticationError.ReadAttributes = path => path.StartsWith(share, StringComparison.OrdinalIgnoreCase)
                ? throw new IOException("認証の拒否", unchecked((int)0x8007052E))
                : originalRead(path);

            Assert.True(Check("IsAccessDenied", scope, share + @"\a.png"));
            Assert.False(Check("IsAccessDenied", scope, temp.CreateFile("local.png")));
        }
        finally
        {
            NetworkAuthenticationError.ReadAttributes = originalRead;
            NetworkAuthenticationError.ClearDenial(share);
        }
    }

    [Fact]
    public void 共有へのリンクの配下は共有と同じく一度しか試さないこと()
    {
        var scope = NewScope();
        using var temp = new TempDirectory("denied-link");
        var link = temp.Combine("link");
        var share = $@"\\kiriha-test-{Guid.NewGuid():N}\share";
        var target = share;
        var deny = false;
        var attempts = 0;
        var originalRead = NetworkAuthenticationError.ReadAttributes;
        var originalLink = NetworkAuthenticationError.ReadLinkTarget;
        try
        {
            NetworkAuthenticationError.ReadLinkTarget = path => path == link ? target : originalLink(path);
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (!path.StartsWith(link, StringComparison.OrdinalIgnoreCase)) return originalRead(path);
                if (!deny) return FileAttributes.Directory;
                attempts++;
                throw new IOException("認証の拒否", unchecked((int)0x8007052E));
            };
            // フォルダーを開くときの確認でリンクを覚える
            NetworkAuthenticationError.ThrowIfDenied(link, automatic: true);
            deny = true;

            foreach (var name in new[] { "a", "b", "c" })
                Assert.True(Check("IsAccessDenied", scope, Path.Combine(link, name)));
            NetworkAuthenticationError.ClearDenial(share);
            // 控えの期限が切れた後も、この世代では兄弟の項目を試さない
            Assert.True(Check("IsAccessDenied", scope, Path.Combine(link, "d")));
            Assert.Equal(1, attempts);
            Assert.False(Check("IsAccessDenied", scope, temp.Combine(@"link2\a")));

            // 参照先が変わったら古い対応を残さない
            target = temp.Combine("real");
            deny = false;
            NetworkAuthenticationError.ThrowIfDenied(link, automatic: false);
            Assert.False(Check("IsAccessDenied", scope, Path.Combine(link, "e")));
        }
        finally
        {
            NetworkAuthenticationError.ReadAttributes = originalRead;
            NetworkAuthenticationError.ReadLinkTarget = originalLink;
            NetworkAuthenticationError.ClearDenial(share);
        }
    }

    [Fact]
    public void 共有へのファイルのリンクは読めなかった後に覚えて参照先を確かめること()
    {
        var scope = NewScope();
        using var temp = new TempDirectory("denied-file-link");
        var link = temp.Combine("photo.png");
        var share = $@"\\kiriha-test-{Guid.NewGuid():N}\share";
        var attempts = 0;
        var originalRead = NetworkAuthenticationError.ReadAttributes;
        var originalLink = NetworkAuthenticationError.ReadLinkTarget;
        // 控えが残っていると事前の判定でリンクを読むので、控えの無い状態から始める。
        ((System.Collections.IDictionary)typeof(NetworkAuthenticationError)
            .GetField("Denials", Hidden)!.GetValue(null)!).Clear();
        try
        {
            NetworkAuthenticationError.ReadLinkTarget = path => path == link ? share + @"\photo.png" : originalLink(path);
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (path == link) return FileAttributes.ReparsePoint;
                if (!path.StartsWith(share, StringComparison.OrdinalIgnoreCase)) return originalRead(path);
                attempts++;
                throw new IOException("認証の拒否", unchecked((int)0x8007052E));
            };

            Assert.False(Check("IsAccessDenied", scope, link));
            Assert.True(Check("IsAccessDeniedAfterFailure", scope, link));
            Assert.True(Check("IsAccessDenied", scope, link));
            Assert.Equal(1, attempts);
        }
        finally
        {
            NetworkAuthenticationError.ReadAttributes = originalRead;
            NetworkAuthenticationError.ReadLinkTarget = originalLink;
            NetworkAuthenticationError.ClearDenial(share);
        }
    }

    [Fact]
    public Task 別の場所を読めても拒否した共有の世代は作り直さないこと() => OnUiThread(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("keep-denied");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var scope = NewScope();
            var denied = (DeniedShares)scope.GetType().GetProperty("Denied")!.GetValue(scope)!;
            denied.Add($@"\\kiriha-test-{Guid.NewGuid():N}\share\a");
            var field = typeof(TabViewModel).GetField("_windowsIconScope", Hidden)!;
            field.SetValue(tab, scope);

            tab.EnsureCurrentPathAvailable();
            await Task.Delay(500);

            Assert.Same(scope, field.GetValue(tab));
        }
        finally { tab.Detach(); }
    });

    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static object NewScope()
        => Activator.CreateInstance(typeof(TabViewModel).GetNestedType("ThumbnailScope", Hidden)!, CancellationToken.None)!;

    private static bool Check(string method, object scope, string path)
        => (bool)typeof(TabViewModel).GetMethod(method, Hidden)!.Invoke(null, [scope, path])!;

    [Fact]
    public Task SetSelection_ギャラリーの複数選択は主表示を消さないこと() => OnUiThread(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("gallery-multi-select");
        File.WriteAllText(temp.Combine("a.txt"), "本文");
        File.WriteAllText(temp.Combine("b.txt"), "b");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SetPreviewEnabled(true);
            tab.ViewMode = ViewMode.Gallery;
            await WaitUntilAsync(() => tab.PreviewText == "本文", "本文の表示");

            tab.SetSelection(tab.Entries.ToList());

            Assert.Equal("本文", tab.PreviewText);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 利用者の操作で一覧を読めたら拒否で止めた行を取り直すこと() => OnUiThread(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("icon-denied-retry");
        temp.CreateFile("a.png");
        var tab = await OpenAsync(temp.Root, new ShellOptions { IconSet = FileIconSet.Windows });
        var originalRoot = NetworkAuthenticationError.IsLocalRoot;
        var originalRead = NetworkAuthenticationError.ReadAttributes;
        var attempts = 0;
        try
        {
            var entry = Find(tab, "a.png");
            tab.SetThumbnailViewport(entry, entry, true);
            // 画面と同じく、可視登録の作り直しを求められたら行を登録して要求し直す。
            tab.ThumbnailViewportResetRequested += (_, _) =>
            {
                tab.SetThumbnailViewport(entry, entry, true);
                _ = tab.EnsureWindowsIconAsync(entry);
            };
            var denied = true;
            NetworkAuthenticationError.IsLocalRoot = _ => false;
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (path != entry.FullPath) return originalRead(path);
                Interlocked.Increment(ref attempts);
                return Volatile.Read(ref denied)
                    ? throw new IOException("認証の拒否", unchecked((int)0x8007052E))
                    : originalRead(path);
            };
            await tab.EnsureWindowsIconAsync(entry);
            Assert.Equal(1, Volatile.Read(ref attempts));
            Volatile.Write(ref denied, false);

            await tab.NavigateToAsync(temp.Root);

            await WaitUntilAsync(() => Volatile.Read(ref attempts) >= 2, "アイコンの取り直し");
        }
        finally
        {
            NetworkAuthenticationError.ReadAttributes = originalRead;
            NetworkAuthenticationError.ClearDenial(temp.Root);
            NetworkAuthenticationError.IsLocalRoot = originalRoot;
            tab.Detach();
        }
    });

    [Fact]
    public Task サムネイルを使わない表示中に書き換わった行も版を進めること() => OnUiThread(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("thumbnail-version");
        File.WriteAllText(temp.Combine("a.png"), "1");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var entry = Find(tab, "a.png");
            var version = entry.ThumbnailVersion;
            File.WriteAllText(temp.Combine("a.png"), "123");

            await tab.NavigateToAsync(temp.Root);

            await WaitUntilAsync(() => entry.ThumbnailVersion > version, "版の更新");
        }
        finally { tab.Detach(); }
    });
}
