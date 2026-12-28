using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// 鮮鋭化とガンマの設定は static（全タブ共通の状態）なので、これを書き換えるテストは
/// 他のどのテストとも並列にしない。MainWindowViewModel のコンストラクターなど、コレクション外のテストも
/// 同じ static を書くため、並列に走らせると変えられた強さで結果を比べてしまう。
/// </summary>
[CollectionDefinition(SharpenSettingsCollection.Name, DisableParallelization = true)]
public sealed class SharpenSettingsCollection
{
    public const string Name = "鮮鋭化・ガンマ設定を書き換える直列テスト";
}
