using System.Runtime.InteropServices;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// 保存したウィンドウ位置から実在するモニターの作業領域を引き当てる判断。
/// 実在モニターの作業領域は、同じ Win32 API から読んだ主モニターの値を期待値にする。
/// </summary>
public sealed partial class WindowPlacementServiceTests
{
    private const uint MonitorDefaultToPrimary = 1;

    [Theory]
    [InlineData(0, 10)]
    [InlineData(10, 0)]
    [InlineData(-1, 10)]
    [InlineData(10, -5)]
    public void 幅または高さが正でない保存値は拒否する(int width, int height)
    {
        var resolved = WindowPlacementService.TryResolveSavedMonitor(0, 0, width, height, out var area);

        Assert.False(resolved);
        Assert.Equal(default, area);
    }

    [Fact]
    public void 作業領域と完全に一致する保存値は主モニターの作業領域を返す()
    {
        var work = ReadPrimaryWorkArea();

        var resolved = WindowPlacementService.TryResolveSavedMonitor(work.X, work.Y, work.Width, work.Height, out var area);

        Assert.True(resolved);
        Assert.Equal(work, area);
    }

    [Fact]
    public void 原点だけ一致する保存値も作業領域の実寸で返す()
    {
        var work = ReadPrimaryWorkArea();

        var resolved = WindowPlacementService.TryResolveSavedMonitor(work.X, work.Y, work.Width / 2, work.Height / 2, out var area);

        Assert.True(resolved);
        Assert.Equal(work, area);
    }

    [Fact]
    public void 大きさだけ一致する保存値も作業領域の実位置で返す()
    {
        var work = ReadPrimaryWorkArea();

        var resolved = WindowPlacementService.TryResolveSavedMonitor(work.X + 1, work.Y + 1, work.Width, work.Height, out var area);

        Assert.True(resolved);
        Assert.Equal(work, area);
    }

    [Fact]
    public void 原点も大きさも作業領域と異なる保存値は拒否する()
    {
        var work = ReadPrimaryWorkArea();

        var resolved = WindowPlacementService.TryResolveSavedMonitor(work.X + 1, work.Y + 1, work.Width - 2, work.Height - 2, out var area);

        Assert.False(resolved);
        Assert.Equal(default, area);
    }

    [Fact]
    public void どのモニターにも掛からない保存値は拒否する()
    {
        var resolved = WindowPlacementService.TryResolveSavedMonitor(-1_000_000, -1_000_000, 800, 600, out var area);

        Assert.False(resolved);
        Assert.Equal(default, area);
    }

    private static MonitorWorkingArea ReadPrimaryWorkArea()
    {
        var monitor = MonitorFromPoint(new TestPoint { X = 0, Y = 0 }, MonitorDefaultToPrimary);
        var info = new TestMonitorInfo { Size = (uint)Marshal.SizeOf<TestMonitorInfo>() };
        Assert.True(GetMonitorInfoW(monitor, ref info), "主モニターの情報を取得できません。");
        return new MonitorWorkingArea(
            info.WorkLeft, info.WorkTop, info.WorkRight - info.WorkLeft, info.WorkBottom - info.WorkTop);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestPoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestMonitorInfo
    {
        public uint Size;
        public int MonitorLeft;
        public int MonitorTop;
        public int MonitorRight;
        public int MonitorBottom;
        public int WorkLeft;
        public int WorkTop;
        public int WorkRight;
        public int WorkBottom;
        public uint Flags;
    }

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(TestPoint point, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint monitor, ref TestMonitorInfo info);
}
