namespace Kiriha.Services;

/// <summary>保存してあったビューアーのウィンドウ配置（幅・高さは DIP、位置は物理ピクセル）。</summary>
internal readonly record struct MediaViewerSavedPlacement(double Width, double Height, int X, int Y, bool Maximized);

/// <summary>ビューアーを開くときに使うウィンドウ配置。<see cref="Position"/> が null のときは OS 任せの中央。</summary>
internal readonly record struct MediaViewerFrame(double Width, double Height, (int X, int Y)? Position, bool Maximized);

/// <summary>
/// ビューアーのウィンドウサイズ・位置・最大化の復元値を決める純粋関数。
/// 保存値が壊れていたり、モニター構成が変わっていたりしても、見失わない位置と大きさへ寄せる。
/// </summary>
internal static class MediaViewerPlacement
{
    /// <summary>未保存・小さすぎる値のときの既定サイズ。</summary>
    public const double DefaultWidth = 1280;

    public const double DefaultHeight = 800;

    public const double MinimumWidth = 360;

    public const double MinimumHeight = 240;

    /// <summary>保存サイズがこれ以下なら壊れた値（最小化直後の値など）として既定へ戻す。</summary>
    private const double ValidSizeThreshold = 200;

    /// <summary>作業領域に対して、ビューアーが占めてよい最大の割合。</summary>
    private const double MaxWorkAreaRatio = 0.9;

    /// <summary>
    /// 復元用の配置を決める。
    /// </summary>
    /// <param name="saved">保存値。「ウィンドウのサイズと位置を保存する」が OFF のときは null（既定サイズで中央）。</param>
    /// <param name="workArea">表示先（メインウィンドウのある画面）の作業領域（物理ピクセル）。分からなければ null。</param>
    /// <param name="scaling">表示先の拡大率（DIP から物理ピクセルへ）。</param>
    /// <param name="isOnAnyMonitor">位置がどれかのモニターに載るか。</param>
    public static MediaViewerFrame Resolve(
        MediaViewerSavedPlacement? saved,
        (int X, int Y, int Width, int Height)? workArea,
        double scaling,
        Func<int, int, bool> isOnAnyMonitor)
    {
        if (!double.IsFinite(scaling) || scaling <= 0)
        {
            scaling = 1.0;
        }

        var width = DefaultWidth;
        var height = DefaultHeight;
        if (saved is { } s
            && double.IsFinite(s.Width) && double.IsFinite(s.Height)
            && s.Width > ValidSizeThreshold && s.Height > ValidSizeThreshold)
        {
            width = s.Width;
            height = s.Height;
        }

        if (workArea is { } area)
        {
            // 作業領域（物理ピクセル）の 9 割を DIP へ直した上限。縮めるだけで、最小サイズは割らない。
            width = Math.Min(width, area.Width * MaxWorkAreaRatio / scaling);
            height = Math.Min(height, area.Height * MaxWorkAreaRatio / scaling);
        }

        width = Math.Max(width, MinimumWidth);
        height = Math.Max(height, MinimumHeight);

        (int X, int Y)? position = null;
        if (saved is { X: not int.MinValue, Y: not int.MinValue } p && isOnAnyMonitor(p.X, p.Y))
        {
            position = (p.X, p.Y);
        }
        else if (workArea is { } center)
        {
            // 作業領域の中央（位置は物理ピクセルなのでサイズを拡大率で換算する）
            var x = center.X + (int)Math.Round((center.Width - width * scaling) / 2);
            var y = center.Y + (int)Math.Round((center.Height - height * scaling) / 2);
            position = (Math.Max(x, center.X), Math.Max(y, center.Y));
        }

        return new MediaViewerFrame(width, height, position, saved?.Maximized ?? false);
    }
}
