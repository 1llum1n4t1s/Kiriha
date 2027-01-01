using Xunit;

namespace Kiriha.Tests;

[CollectionDefinition(SharpenSettingsCollection.Name, DisableParallelization = true)]
public sealed class SharpenSettingsCollection
{
    public const string Name = "鮮鋭化・ガンマ設定を書き換える直列テスト";
}
