using System.Globalization;

namespace Kiriha.Tests;

internal static class CultureScope
{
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
