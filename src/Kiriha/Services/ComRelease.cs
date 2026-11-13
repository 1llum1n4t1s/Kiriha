using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Kiriha.Services;

/// <summary>
/// source-generated COM（<see cref="StrategyBasedComWrappers"/>）の RCW の生成と後始末。
///
/// RCW の生成は必ず <see cref="Wrap{T}"/>（所有ポインター）か <see cref="WrapBorrowed{T}"/>（借用ポインター）を通す。
/// <c>CreateObjectFlags.None</c> で <c>GetOrCreateObjectForComInstance</c> を呼んだり、生成マーシャラー既定の
/// 戻り値・out 引数・sink 引数で RCW を受け取ったりすると、<see cref="Release"/> を呼んでも COM 参照が落ちない
/// （<see cref="ComObject.FinalRelease"/> は UniqueInstance で作った RCW だけを解放する）。
/// その参照は GC のファイナライザまで残り、STA の終了・CoUninitialize の後に別スレッドで解放される。
/// </summary>
internal static class ComRelease
{
    /// <summary>
    /// アプリ全体で共有する ComWrappers。生成フラグは常に UniqueInstance なので、共有しても
    /// RCW がキャッシュで使い回されることはない（呼び出しごとに独立した RCW と COM 参照を持つ）。
    /// </summary>
    private static readonly StrategyBasedComWrappers Wrappers = new();

    /// <summary>
    /// 呼び出し側が所有する COM ポインター（CoCreateInstance や out 引数で受け取った、AddRef 済みのもの）を
    /// UniqueInstance の RCW で包み、生ポインター側の参照を手放す。
    ///
    /// 成功・失敗にかかわらず <paramref name="pointer"/> の所有権はこのメソッドへ移る（finally で
    /// <see cref="Marshal.Release"/> する）。呼び出し側は後で同じポインターを Release してはいけない。
    /// 戻り値の RCW は使い終えたら <see cref="Release"/> で解放する。
    /// </summary>
    /// <exception cref="InvalidCastException">オブジェクトが <typeparamref name="T"/> を実装していない。RCW は解放済み。</exception>
    internal static T Wrap<T>(nint pointer) where T : class
    {
        ArgumentOutOfRangeException.ThrowIfZero(pointer);
        object rcw;
        try
        {
            rcw = Wrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            // RCW は自分の参照を AddRef して持つので、生ポインター側の参照はここで落とす。
            Marshal.Release(pointer);
        }

        return Cast<T>(rcw);
    }

    /// <summary>
    /// 呼び出し側が所有していない（借用した）COM ポインターを UniqueInstance の RCW で包む。
    ///
    /// <see cref="Wrap{T}"/> と違い、生ポインターの参照には触れない（Release しない）。
    /// sink のコールバック引数のように、呼び出し元が所有権を持ち続けるポインター専用。
    /// RCW が自分で AddRef した分は、使い終えたら <see cref="Release"/> で落とす。
    /// </summary>
    /// <exception cref="InvalidCastException">オブジェクトが <typeparamref name="T"/> を実装していない。RCW は解放済み。</exception>
    internal static T WrapBorrowed<T>(nint pointer) where T : class
    {
        ArgumentOutOfRangeException.ThrowIfZero(pointer);
        var rcw = Wrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);
        return Cast<T>(rcw);
    }

    /// <summary>
    /// <see cref="Wrap{T}"/> / <see cref="WrapBorrowed{T}"/> で作った RCW が保持している COM 参照を明示的に落とす。
    /// COM オブジェクトを使い終えたら必ずこれを呼ぶ。
    ///
    /// 効くのは UniqueInstance で作った RCW だけ。<c>CreateObjectFlags.None</c> や生成マーシャラー既定で作った
    /// RCW では <see cref="ComObject.FinalRelease"/> が何もせず、参照は GC まで残る。
    ///
    /// 生成される RCW の実体は <see cref="ComObject"/> で、<see cref="IDisposable"/> を実装していない。
    /// そのため <c>(obj as IDisposable)?.Dispose()</c> や <c>using</c> は無言で何もしない。
    /// （動画の絵が止まった不具合は、<c>IWICBitmap::Lock</c> のロックがこの理由で解放されずに残ったもので、
    /// 対処は Lock をやめて <c>CopyPixels</c> で読むことだった。詳細は references/architecture.md の
    /// 「Media Foundation フレームサーバ」を参照。）
    ///
    /// 呼んだ後の RCW は使用できない。まだ誰かが参照している可能性がある間は呼ばないこと。
    /// </summary>
    internal static void Release(object? comObject)
        => (comObject as ComObject)?.FinalRelease();

    private static T Cast<T>(object rcw) where T : class
    {
        try
        {
            return (T)rcw;
        }
        catch
        {
            // QueryInterface に失敗した RCW は誰も参照しないので、ここで COM 参照を落としてから投げる。
            Release(rcw);
            throw;
        }
    }
}
