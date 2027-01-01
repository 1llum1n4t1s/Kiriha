using System.Numerics;
using System.Runtime.Intrinsics;
using Avalonia;

namespace Kiriha.Services;

internal sealed class ScanlineDownscaler
{
    private readonly PixelSize _source;
    private readonly PixelSize _target;
    private readonly int[] _columns;
    private readonly float[] _firstWeights;
    private readonly float _columnWeight;
    private readonly Vector4[] _reduced;
    private Vector4[] _current;
    private Vector4[] _next;
    private int _sourceRow;

    public ScanlineDownscaler(PixelSize source, PixelSize target)
    {
        if (target.Width < 1 || target.Height < 1 || target.Width > source.Width || target.Height > source.Height)
            throw new ArgumentOutOfRangeException(nameof(target));
        _source = source;
        _target = target;
        _columns = new int[source.Width];
        _firstWeights = new float[source.Width];
        _columnWeight = (float)target.Width / source.Width;
        for (var x = 0; x < source.Width; x++)
            (_columns[x], _firstWeights[x]) = Cover(x, source.Width, target.Width);
        _reduced = new Vector4[target.Width + 1];
        _current = new Vector4[target.Width];
        _next = new Vector4[target.Width];
    }

    public void AddRow(ReadOnlySpan<uint> row, Span<uint> destination, int destinationStride)
    {
        if (row.Length != _source.Width) throw new ArgumentException("行の画素数が元画像の幅と違います。", nameof(row));
        if (_sourceRow >= _source.Height) throw new InvalidOperationException("元画像の高さを超える行は足せません。");

        ReduceColumns(row);
        var (targetRow, first) = Cover(_sourceRow, _source.Height, _target.Height);
        var second = ((float)_target.Height / _source.Height) - first;
        for (var x = 0; x < _current.Length; x++)
        {
            _current[x] += _reduced[x] * first;
            _next[x] += _reduced[x] * second;
        }

        _sourceRow++;
        if ((long)_sourceRow * _target.Height < (targetRow + 1L) * _source.Height) return;

        WriteRow(destination.Slice(targetRow * destinationStride, _target.Width));
        (_current, _next) = (_next, _current);
        Array.Clear(_next);
    }

    private void ReduceColumns(ReadOnlySpan<uint> row)
    {
        Array.Clear(_reduced);
        for (var x = 0; x < row.Length; x++)
        {
            var bytes = Vector128.CreateScalarUnsafe(row[x]).AsByte();
            var pixel = Vector128.ConvertToSingle(
                Vector128.WidenLower(Vector128.WidenLower(bytes)).AsInt32()).AsVector4();
            var column = _columns[x];
            var first = _firstWeights[x];
            _reduced[column] += pixel * first;
            _reduced[column + 1] += pixel * (_columnWeight - first);
        }
    }

    private void WriteRow(Span<uint> destination)
    {
        for (var x = 0; x < destination.Length; x++)
        {
            var value = Vector4.Clamp(_current[x] + new Vector4(0.5f), Vector4.Zero, new Vector4(255));
            destination[x] = (uint)value.X | ((uint)value.Y << 8) | ((uint)value.Z << 16) | ((uint)value.W << 24);
        }
    }

    private static (int Index, float FirstWeight) Cover(int position, int source, int target)
    {
        var start = (long)position * target;
        var index = (int)(start / source);
        var boundary = (index + 1L) * source;
        return (index, (float)Math.Min(target, boundary - start) / source);
    }
}
