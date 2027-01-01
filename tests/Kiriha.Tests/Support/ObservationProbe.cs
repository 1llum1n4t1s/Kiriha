using System.Collections;
using System.Reflection;
using Kiriha.Services;

namespace Kiriha.Tests;

internal static class ObservationProbe
{
    private static readonly FieldInfo ObservationsField =
        typeof(DirectoryObservationService).GetField("Observations", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DirectoryObservationService.Observations が見つかりません");

    private static IDictionary Map => (IDictionary)ObservationsField.GetValue(null)!;

    public static object? Find(string path) => Map[path];
}
