using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>セットアップ引数の解釈。インストール先がユーザーデータや保全先と重なる指定は、保全前に拒否する。</summary>
public sealed class InstallArgumentsTests
{
    private const string Root = @"C:\InstallRoot";

    public sealed class PayloadArgumentsTests
    {
        [Fact]
        public void 引数が空ならインストール先だけを渡す()
            => Assert.Equal(["--installto", Root], InstallArguments.PayloadArguments([], Root));

        [Fact]
        public void 他の引数は順序を保って残す()
            => Assert.Equal(["--silent", "--log", "a.log", "--installto", Root],
                InstallArguments.PayloadArguments(["--silent", "--log", "a.log"], Root));

        [Theory]
        [InlineData("-t")]
        [InlineData("--installto")]
        public void 既存のインストール先指定は値ごと取り除いて置き換える(string option)
            => Assert.Equal(["--silent", "--installto", Root],
                InstallArguments.PayloadArguments(["--silent", option, @"D:\Old"], Root));

        [Fact]
        public void イコール形式のインストール先指定は取り除いて置き換える()
            => Assert.Equal(["--silent", "--installto", Root],
                InstallArguments.PayloadArguments(["--installto=D:\\Old", "--silent"], Root));

        [Fact]
        public void 値の無い末尾のインストール先指定も取り除く()
            => Assert.Equal(["--silent", "--installto", Root],
                InstallArguments.PayloadArguments(["--silent", "-t"], Root));

        [Fact]
        public void 区切りがあれば末尾に一つだけ付けて以降の引数は渡さない()
            => Assert.Equal(["--silent", "--installto", Root, "--"],
                InstallArguments.PayloadArguments(["--silent", "--", "ignored", "-t", "x"], Root));
    }

    public sealed class ParseInstallRootTests : IDisposable
    {
        private readonly TempDirectory _temp = new("install-args");

        private string Local => _temp.Root;

        public void Dispose() => _temp.Dispose();

        private string Parse(params string[] args) => InstallArguments.ParseInstallRoot(args, Local);

        private string AppRoot => StorageLayout.App(Local);

        [Fact]
        public void 基点が相対パスなら拒否する()
        {
            var error = Assert.Throws<IOException>(() => InstallArguments.ParseInstallRoot([], @"relative\local"));

            Assert.Equal("ユーザーデータの基点が絶対パスではありません。", error.Message);
        }

        [Fact]
        public void 指定が無ければ既定のアプリ保存先を返す()
            => Assert.Equal(AppRoot, Parse());

        [Theory]
        [InlineData("-s")]
        [InlineData("--silent")]
        [InlineData("-v")]
        [InlineData("--verbose")]
        public void 無人実行と詳細ログの指定は既定の保存先に影響しない(string option)
            => Assert.Equal(AppRoot, Parse(option));

        [Theory]
        [InlineData("-l")]
        [InlineData("--log")]
        public void ログの保存先を値として読み飛ばす(string option)
            => Assert.Equal(AppRoot, Parse(option, "setup.log"));

        [Fact]
        public void イコール形式のログの保存先も読み飛ばす()
            => Assert.Equal(AppRoot, Parse("--log=setup.log"));

        [Theory]
        [InlineData("-l")]
        [InlineData("--log")]
        public void ログの保存先が末尾で欠けていれば拒否する(string option)
            => Assert.Equal("セットアップログの保存先がありません。",
                Assert.Throws<ArgumentException>(() => Parse(option)).Message);

        [Theory]
        [InlineData("-x")]
        [InlineData(" ")]
        [InlineData("")]
        public void ログの保存先が次の指定または空白なら拒否する(string next)
            => Assert.Equal("セットアップログの保存先がありません。",
                Assert.Throws<ArgumentException>(() => Parse("--log", next)).Message);

        [Theory]
        [InlineData("--log=")]
        [InlineData("--log=  ")]
        public void イコール形式のログの保存先が空なら拒否する(string argument)
            => Assert.Equal("セットアップログの保存先がありません。",
                Assert.Throws<ArgumentException>(() => Parse(argument)).Message);

        [Fact]
        public void 区切りだけなら受け付ける()
            => Assert.Equal(AppRoot, Parse("--"));

        [Fact]
        public void 区切りの後ろに引数があれば保全前に拒否する()
            => Assert.Throws<ArgumentException>(() => Parse("--", "folder"));

        [Theory]
        [InlineData("-t")]
        [InlineData("--installto")]
        public void インストール先の値が末尾で欠けていれば拒否する(string option)
            => Assert.Equal("インストール先の指定がありません。",
                Assert.Throws<ArgumentException>(() => Parse(option)).Message);

        [Theory]
        [InlineData("-t")]
        [InlineData("--installto")]
        public void インストール先の値が次の指定なら拒否する(string option)
            => Assert.Equal("インストール先の指定がありません。",
                Assert.Throws<ArgumentException>(() => Parse(option, "--silent")).Message);

        [Theory]
        [InlineData("--installto=")]
        [InlineData("--installto=  ")]
        public void インストール先の値が空なら拒否する(string argument)
            => Assert.Equal("インストール先の指定が重複、または空です。",
                Assert.Throws<ArgumentException>(() => Parse(argument)).Message);

        [Fact]
        public void インストール先の値が空白なら拒否する()
            => Assert.Equal("インストール先の指定が重複、または空です。",
                Assert.Throws<ArgumentException>(() => Parse("-t", " ")).Message);

        [Fact]
        public void インストール先を二回指定したら拒否する()
        {
            var first = Path.Combine(Local, "one");
            var second = Path.Combine(Local, "two");

            var error = Assert.Throws<ArgumentException>(() => Parse("-t", first, "--installto=" + second));

            Assert.Equal("インストール先の指定が重複、または空です。", error.Message);
        }

        [Fact]
        public void 未知の引数は内容を示して拒否する()
            => Assert.Equal("保全手順が判断できないセットアップ引数です: --unknown",
                Assert.Throws<ArgumentException>(() => Parse("--unknown")).Message);

        [Theory]
        [InlineData("-t")]
        [InlineData("--installto")]
        public void 指定したインストール先を絶対パスで返す(string option)
        {
            var target = Path.Combine(Local, "Custom", "Kiriha");

            Assert.Equal(target, Parse(option, target));
        }

        [Fact]
        public void イコール形式の指定は末尾の区切りと相対表記を畳んで返す()
        {
            var target = Path.Combine(Local, "Custom", "Kiriha");

            Assert.Equal(target, Parse("--installto=" + Path.Combine(Local, "Custom", "x", "..", "Kiriha") + Path.DirectorySeparatorChar));
        }

        [Fact]
        public void 保存先の基点そのものは既定のアプリ保存先へ読み替える()
            => Assert.Equal(AppRoot, Parse("-t", StorageLayout.Root(Local)));

        [Theory]
        [InlineData("Kiriha.UserDataX")]
        [InlineData("Kiriha.SetupDataX")]
        [InlineData("Kiriha.InstallMigrationX")]
        [InlineData("Kiriha2")]
        public void 保全先と名前が前方一致するだけの別フォルダーは許可する(string name)
        {
            var target = Path.Combine(Local, name);

            Assert.Equal(target, Parse("-t", target));
        }

        [Fact]
        public void 保存先の基点の下のユーザーデータは拒否する()
            => AssertOverlaps(Path.Combine(StorageLayout.Root(Local), "UserData"), "インストール先がユーザーデータの保存先と重なっています。");

        [Fact]
        public void ユーザーデータの下のフォルダーは拒否する()
            => AssertOverlaps(Path.Combine(StorageLayout.Root(Local), "UserData", "Sub"), "インストール先がユーザーデータの保存先と重なっています。");

        [Fact]
        public void ユーザーデータを含む親フォルダーは拒否する()
            => AssertOverlaps(Local, "インストール先がユーザーデータの保存先と重なっています。");

        [Theory]
        [InlineData("Kiriha.SetupData")]
        [InlineData("Kiriha.SetupData\\Sub")]
        public void 旧配置のセットアップ保全先と重なる指定は拒否する(string relative)
            => AssertOverlaps(Path.Combine(Local, relative), "インストール先がセットアップ保全の保存先と重なっています。");

        [Theory]
        [InlineData("Kiriha\\SetupData")]
        [InlineData("Kiriha\\SetupData\\Sub")]
        [InlineData("Kiriha.UserData")]
        [InlineData("Kiriha.UserData\\Sub")]
        [InlineData("Kiriha.InstallMigration")]
        [InlineData("Kiriha.InstallMigration\\Sub")]
        public void 新旧の保全先と退避先と重なる指定は拒否する(string relative)
            => AssertOverlaps(Path.Combine(Local, relative), "インストール先がユーザーデータまたは保全先と重なっています。");

        [Theory]
        [InlineData("Kagayoi\\Kiriha")]
        [InlineData("Kagayoi\\Kiriha\\Sub")]
        [InlineData("Kagayoi\\Kiriha.SetupData")]
        [InlineData("Kagayoi\\Kiriha.SetupData\\Sub")]
        public void 移行前のユーザーデータと保全先と重なる指定は拒否する(string relative)
            => AssertOverlaps(Path.Combine(Local, relative), "インストール先が移行前のユーザーデータや保全先と重なっています。");

        [Fact]
        public void リンクを経由するインストール先は拒否する()
        {
            var real = _temp.CreateSubDirectory("real");
            var link = _temp.Combine("link");
            TestJunction.Create(link, real);

            var error = Assert.Throws<IOException>(() => Parse("-t", Path.Combine(link, "app")));

            Assert.StartsWith("リンクを経由する保存先は使用できません: ", error.Message);
        }

        private void AssertOverlaps(string target, string expectedMessage)
            => Assert.Equal(expectedMessage, Assert.Throws<IOException>(() => Parse("-t", target)).Message);
    }
}
