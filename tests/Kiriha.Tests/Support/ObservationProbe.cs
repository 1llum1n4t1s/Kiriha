using System.Collections;
using System.Reflection;
using Kiriha.Services;

namespace Kiriha.Tests;

/// <summary>
/// <see cref="DirectoryObservationService"/> の内部状態（正規化パス→Observation）を検査するプローブ。
/// 「同一パスなら watcher は1個」「参照カウント 0 で解放」という観測しづらい契約を確認するためだけに使う。
/// </summary>
internal static class ObservationProbe
{
    private static readonly FieldInfo ObservationsField =
        typeof(DirectoryObservationService).GetField("Observations", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DirectoryObservationService.Observations が見つかりません");

    private static IDictionary Map => (IDictionary)ObservationsField.GetValue(null)!;

    /// <summary>指定パスの共有 Observation（無ければ null）。参照等価性で watcher の同一性を判定できる。</summary>
    public static object? Find(string path) => Map[path];
}
