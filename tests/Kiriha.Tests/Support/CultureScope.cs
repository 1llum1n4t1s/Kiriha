using System.Globalization;

namespace Kiriha.Tests;

internal static class CultureScope
{
    /// <summary>
    /// 指定カルチャを固定した専用スレッド上で検証を実行する。
    /// CurrentCulture は非同期フローへ伝播するため、専用スレッドに閉じ込めて他テストへ漏らさない。
    /// 空文字を渡すと ja-JP（本アプリの配布ロケール）を使う。
    /// </summary>
    public static void With(string cultureName, Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var culture = CultureInfo.GetCultureInfo(cultureName.Length == 0 ? "ja-JP" : cultureName);
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = culture;
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            throw new Xunit.Sdk.XunitException(error.ToString());
        }
    }
}
