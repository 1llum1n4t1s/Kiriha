using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// 鮮鋭化とガンマの設定は static（全タブ共通の状態）なので、これを書き換えるテストは
/// 直列に走らせる。並列に走らせると、隣のテストが変えた強さで結果を比べてしまう。
/// </summary>
[CollectionDefinition(SharpenSettingsCollection.Name)]
public sealed class SharpenSettingsCollection
{
    public const string Name = "鮮鋭化・ガンマ設定を書き換える直列テスト";
}
