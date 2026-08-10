using System.Text;

namespace Kiriha.Services;

/// <summary>
/// 「書いている途中で落ちても元ファイルが壊れない」書き込み。
///
/// <see cref="File.WriteAllBytes(string, byte[])"/> は先に対象を 0 バイトへ切り詰めてから書くため、
/// 途中でプロセスが終了したり I/O が失敗したりすると、元の中身が失われた中途半端なファイルが残る。
/// 設定 JSON なら既定値へ戻るだけで済むが、ギャラリーの回転はユーザーの写真そのものを書き換える
/// ので、失敗が即データ損失になる。そこで同じディレクトリへ一時ファイルを書き切ってから、
/// 置き換え（<see cref="File.Replace(string, string, string?)"/>）で本ファイルと差し替える。
/// 置き換えは「成功して新しい内容」か「失敗して元のまま」のどちらかにしかならない。
///
/// 一時ファイルを同じディレクトリに作るのは、別ボリューム間だと置き換えができずコピーになるため
/// （%TEMP% が別ドライブのことは珍しくない）。
/// </summary>
internal static class AtomicFile
{
    /// <summary>バイト列を原子的に書き込む。失敗時は例外を投げ、元ファイルは触らない。</summary>
    /// <param name="backupPath">
    /// 置き換え前の内容を残す先（設定 JSON のように壊れたとき読み戻したいもの向け）。
    /// null なら残さない。退避路の移動になった場合は作られない。
    /// </param>
    public static void WriteAllBytes(string path, byte[] bytes, string? backupPath = null)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full)
            ?? throw new IOException($"書き込み先のディレクトリを特定できません: {path}");
        Directory.CreateDirectory(directory);

        var temporary = Path.Combine(directory, $".kiriha-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                // 置き換え前にディスクまで送っておく（電源断で「置き換えは済んだが中身は空」を避ける）
                stream.Flush(flushToDisk: true);
            }

            Replace(temporary, full, backupPath);
        }
        finally
        {
            // 置き換えに成功していれば既に無い。失敗経路でゴミを残さないための後始末。
            try
            {
                File.Delete(temporary);
            }
            catch (Exception ex)
            {
                Logger.Log($"一時ファイルを削除できませんでした: {temporary}（{ex.GetType().Name}）", LogLevel.Debug);
            }
        }
    }

    /// <summary>文字列を UTF-8（BOM なし）で原子的に書き込む。</summary>
    public static void WriteAllText(string path, string text, string? backupPath = null)
        => WriteAllBytes(path, new UTF8Encoding(false).GetBytes(text), backupPath);

    /// <summary>一時ファイルを本ファイルへ差し替える。</summary>
    private static void Replace(string temporary, string destination, string? backupPath)
    {
        if (!File.Exists(destination))
        {
            File.Move(temporary, destination);
            return;
        }

        try
        {
            // File.Replace は元ファイルの属性・ACL・作成日時を引き継ぐ（写真の書き戻しではこちらが望ましい）。
            File.Replace(temporary, destination, backupPath, ignoreMetadataErrors: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // ReplaceFile を実装しないファイルシステム（クラウド同期ドライブなど）向けの退避路。
            // MoveFileEx 相当なので、こちらも「置き換わるか元のまま」のどちらかで中途半端にはならない。
            Logger.Log($"置き換えに失敗したため移動で差し替えます: {destination}（{ex.GetType().Name}）", LogLevel.Debug);

            // File.Replace は backupPath へ旧内容を残すが、この経路は素の Move なので明示的にコピー
            // しないと退避されない。設定 JSON のように呼び出し側が backupPath を「壊れたとき読み戻す
            // 先」として当てにしているため、ここで欠けると復旧できなくなる。destination の入れ替えより
            // 前にコピーし、退避自体が失敗しても本処理は続行する（バックアップの欠落は本体の書き込み
            // 失敗より軽い）。
            if (backupPath is not null)
            {
                try
                {
                    File.Copy(destination, backupPath, overwrite: true);
                }
                catch (Exception backupEx)
                {
                    Logger.Log($"退避コピーに失敗しました: {backupPath}（{backupEx.GetType().Name}）", LogLevel.Debug);
                }
            }

            File.Move(temporary, destination, overwrite: true);
        }
    }
}
