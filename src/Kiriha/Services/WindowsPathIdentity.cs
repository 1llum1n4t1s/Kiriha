namespace Kiriha.Services;

/// <summary>Windowsパスを大小文字と末尾区切りを無視して比較する。</summary>
internal sealed class WindowsPathIdentity : IEqualityComparer<string>
{
    public static WindowsPathIdentity Instance { get; } = new();

    public bool Equals(string? x, string? y)
        => string.Equals(Normalize(x), Normalize(y), StringComparison.OrdinalIgnoreCase);

    public int GetHashCode(string value)
        => StringComparer.OrdinalIgnoreCase.GetHashCode(Normalize(value));

    /// <summary>
    /// 比較・辞書キーに使う正規形。パス正規化の唯一の正本。
    ///
    /// PC（ドライブ一覧）を表す <see cref="FileSystemService.ComputerPath"/> は空文字なので素通しし、
    /// それ以外は「区切り文字を <c>\</c> へ統一 → 連続区切りを1つへ畳む → 末尾区切りを除去」する。
    /// Windows は <c>/</c> と <c>\</c> を等価に扱い、<c>C:\a\\b</c> と <c>C:\a\b</c> も同じフォルダーを指すため、
    /// 統一しないと同一フォルダーが別のタブ・別の監視キー・別のフォルダー別設定として扱われてしまう。
    /// ルート（<c>C:\</c> や <c>\\server\share</c>）の区切りは意味を持つので除去しない。
    /// </summary>
    internal static string Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "";
        }

        var unified = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return Path.TrimEndingDirectorySeparator(CollapseSeparators(unified));
    }

    /// <summary>
    /// <c>C:</c> のようなドライブ相対表記を、そのドライブの直下（<c>C:\</c>）へ直す。
    ///
    /// Windows では <c>C:</c> は「ドライブ直下」ではなく「そのプロセスにおける C: のカレントディレクトリ」で、
    /// <c>Directory.Exists("C:")</c> は true、<c>Path.GetFullPath("C:")</c> はカレントディレクトリを返す（実測）。
    /// そのまま開くと、エクスプローラーが <c>C:\</c> を開くのに対して Kiriha はインストール先を開いてしまう。
    /// アドレスバー・起動引数・二重起動の受け渡しなど、外から来た文字列を <c>Path.GetFullPath</c> へ
    /// 通すすべての経路でここを先に通す（＝この変換の実装をここ 1 つに保つ）。
    ///
    /// それ以外の文字列は変更せずそのまま返す。
    /// </summary>
    internal static string ExpandDriveRelative(string path)
        => path.Length == 2 && path[1] == ':' && char.IsAsciiLetter(path[0])
            ? path + Path.DirectorySeparatorChar
            : path;

    /// <summary>
    /// シェル・起動引数として渡された文字列を、ファイルシステムへ問い合わせず絶対パスへ直す。
    /// 実在確認は <c>TabViewModel.NavigateToAsync</c> のバックグラウンド列挙へ任せる。
    /// </summary>
    internal static bool TryNormalizeShellPath(string? path, out string normalized)
    {
        normalized = "";
        if (path is null)
        {
            return false;
        }

        var trimmed = TrimShellQuotes(path);
        if (trimmed.Length == 0 || trimmed[0] == '-')
        {
            return false;
        }

        try
        {
            normalized = Normalize(Path.GetFullPath(ExpandDriveRelative(trimmed)));
            return normalized.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 複数のファイルシステム項目が同じ親ディレクトリの子か。
    /// </summary>
    /// <remarks>
    /// <c>IShellFolder.GetUIObjectOf</c> へ渡せる child PIDL は 1 つの親フォルダーに属するものだけ。
    /// ファイル一覧はこの条件を満たすが、複数のお気に入りは別々のフォルダーを選べる。
    /// ここではファイルシステムへ問い合わせず、表記を正規化して親だけを比較する。
    /// 単一項目はシェル名前空間のパスも従来どおり処理できるよう、そのまま許可する。
    /// </remarks>
    internal static bool HaveSameParentDirectory(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return false;
        }

        if (paths.Count == 1)
        {
            return true;
        }

        string? parent = null;
        foreach (var path in paths)
        {
            if (!TryNormalizeShellPath(path, out var normalized))
            {
                return false;
            }

            string? currentParent;
            try
            {
                currentParent = Path.GetDirectoryName(normalized);
            }
            catch
            {
                return false;
            }

            // 複数のドライブ / 共有ルートは、文字列の親フォルダーでは安全に同一性を示せない。
            // シェル項目を省略して Kiriha 共通操作だけを残す方が、別の IShellFolder を混ぜるより安全。
            if (string.IsNullOrEmpty(currentParent))
            {
                return false;
            }

            if (parent is null)
            {
                parent = currentParent;
            }
            else if (!Instance.Equals(parent, currentParent))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 外から来た文字列の前後にある引用符を落とす。
    ///
    /// レジストリのシェル verb は <c>"%1"</c> の形でパスを渡すが、対象が <c>C:\</c> や
    /// <c>\\server\share\</c> のように区切りで終わると、コマンドラインの末尾が <c>\"</c> になる。
    /// <c>CommandLineToArgvW</c>（＝.NET の <c>args</c>）はこれを「エスケープされた引用符」と解釈するため、
    /// 引数に <c>"</c> が紛れ込む。実測（Windows 11）:
    /// <c>"Kiriha.exe" "C:\"</c> → <c>args[0]</c> は <c>C:"</c>、
    /// <c>"Kiriha.exe" "\\server\share\"</c> → <c>\\server\share"</c>。
    /// このままでは <c>Path.GetFullPath</c> が別物のパスを作り、ドライブ直下や共有ルートを
    /// 「Kiriha で開く」「既定のフォルダーアプリ」から開いても目的のフォルダーが出ない。
    ///
    /// Windows のパスに <c>"</c> は使えないので、前後の引用符は無条件に落として構わない。
    /// エクスプローラーの「パスのコピー」も Kiriha の「フォルダーのパスをコピー」も引用符付きで
    /// クリップボードへ入れるため、アドレスバーの解決
    /// （<c>TabViewModel.ResolveTypedPath</c>）からも同じ規則で通す。実装はここ 1 つに保つこと。
    /// </summary>
    internal static string TrimShellQuotes(string path)
        => path.Trim().Trim('"').Trim();

    /// <summary>連続した区切りを1つへ畳む。UNC の先頭 <c>\\</c> だけは意味を持つので保持する。</summary>
    private static string CollapseSeparators(string path)
    {
        // UNC 判定用に先頭の区切りを保ったまま、それ以降の重複だけを畳む。
        var leading = 0;
        while (leading < path.Length && path[leading] == Path.DirectorySeparatorChar)
        {
            leading++;
        }

        // 正規形の入力は割り当てずにそのまま返す。
        if (leading <= 2 && path.AsSpan(leading).IndexOf(@"\\") < 0)
        {
            return path;
        }

        // 先頭が区切り2つ以上なら UNC として \\ に正規化、1つならそのまま、0 なら無し。
        var prefix = leading >= 2 ? @"\\" : path[..leading];
        var builder = new System.Text.StringBuilder(path.Length);
        builder.Append(prefix);

        var previousWasSeparator = false;
        for (var i = leading; i < path.Length; i++)
        {
            var c = path[i];
            if (c == Path.DirectorySeparatorChar)
            {
                if (!previousWasSeparator)
                {
                    builder.Append(c);
                }

                previousWasSeparator = true;
                continue;
            }

            builder.Append(c);
            previousWasSeparator = false;
        }

        return builder.ToString();
    }

    /// <summary>
    /// ドライブ直下（<c>C:\</c>）やネットワーク共有のルート（<c>\\server\share</c>）か。
    /// エクスプローラー同様、これらを移動・コピー・削除・名前の変更の対象にしないための判定。
    /// </summary>
    /// <remarks>
    /// <see cref="Path.GetPathRoot(string?)"/> の戻り値と素の <see cref="string.Equals(string?, string?, StringComparison)"/>
    /// で比べると、同じルートでも表記が違うだけで false になる。実測（.NET 10 / Windows 11）:
    /// <c>C:/</c> と <c>C:\\</c> は root が <c>C:\</c>、<c>\\server\share\</c> と <c>\\server/share</c> は
    /// root が <c>\\server\share</c> を返し、いずれも素の比較では一致しない。
    /// <para>
    /// これは机上の話ではない。<c>MainWindowViewModel.OpenShellPaths</c> は起動引数を
    /// <see cref="Path.GetFullPath(string)"/> だけ通して <c>CurrentPath</c> にするが、GetFullPath は
    /// UNC ルートの末尾区切りを落とさない（実測）。つまりシェルの「Kiriha で開く」やショートカットが
    /// <c>\\server\share\</c> を渡すと、共有ルートを開いたタブが「ルートではない」と判定され、
    /// 統一コンテキストメニューの切り取り / 削除 / 名前の変更が有効になってしまう。
    /// </para>
    /// 正規化を挟むこの判定を唯一の実装にすること（以前はドラッグ側とメニュー側に別実装があり、
    /// ドラッグは弾くのにメニューは通す、という食い違いになっていた）。
    /// </remarks>
    internal static bool IsRoot(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) && Instance.Equals(root, path);
    }

    /// <summary><paramref name="target"/> が <paramref name="candidate"/> 自身またはその子孫か。</summary>
    internal static bool IsSelfOrDescendant(string? candidate, string? target)
    {
        var parent = Normalize(candidate);
        var child = Normalize(target);
        if (parent.Length == 0 || child.Length == 0)
        {
            return false;
        }

        if (Instance.Equals(parent, child))
        {
            return true;
        }

        var prefix = parent.EndsWith(Path.DirectorySeparatorChar)
            ? parent
            : parent + Path.DirectorySeparatorChar;
        return child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
