using System.Globalization;

namespace Kiyo.Core;

/// <summary>
/// Measures what a still photo can't show, over about a second of video: grain that moves and flicker.
/// Works on blocks of brightness samples (0...255), so someone moving in the picture hardly counts.
/// </summary>
public sealed class VideoStats
{
    public const int BlocksX = 24, BlocksY = 14, BlockSize = 8;
    public const int Blocks = BlocksX * BlocksY, SamplesPerBlock = BlockSize * BlockSize;

    private byte[]? _previous;
    private readonly List<double> _grainPerFrame = [];
    private readonly List<double> _brightness = [];
    private long _bright, _dark, _total;

    /// <summary>One frame: <see cref="Blocks"/> x <see cref="SamplesPerBlock"/> brightness samples, block after block.</summary>
    public void Add(byte[] frame)
    {
        if (frame.Length != Blocks * SamplesPerBlock) return;
        if (_previous is not null)
        {
            // The calmest part of the picture that isn't clipped to a flat black or white.
            var textured = new List<int>();
            for (var b = 0; b < Blocks; b++)
            {
                var change = 0;
                for (var i = b * SamplesPerBlock; i < (b + 1) * SamplesPerBlock; i++) change += Math.Abs(frame[i] - _previous[i]);
                if (change > 0) textured.Add(change);
            }
            textured.Sort();
            _grainPerFrame.Add(textured.Count == 0 ? 0 : (double)textured[textured.Count / 4] / SamplesPerBlock);
        }
        _previous = frame;
        long sum = 0;
        foreach (var v in frame)
        {
            sum += v;
            if (v >= 250) _bright++;
            if (v <= 5) _dark++;
        }
        _brightness.Add((double)sum / frame.Length);
        _total += frame.Length;
    }

    /// <summary>
    /// The samples of one BGRA picture: 8x8 pixels, at full resolution, in each block of the grid.
    /// Green stands in for brightness.
    /// </summary>
    public static byte[] Sample(byte[] bgra, int width, int height)
    {
        var samples = new byte[Blocks * SamplesPerBlock];
        var n = 0;
        for (var by = 0; by < BlocksY; by++)
        for (var bx = 0; bx < BlocksX; bx++)
        {
            int x0 = width * bx / BlocksX, y0 = height * by / BlocksY;
            for (var y = y0; y < y0 + BlockSize; y++)
            for (var x = x0; x < x0 + BlockSize; x++)
                samples[n++] = bgra[(y * width + x) * 4 + 1];
        }
        return samples;
    }

    public int Frames => _brightness.Count;
    public double AverageBrightness => _brightness.Count == 0 ? 0 : _brightness.Average();

    /// <summary>Average change per pixel between frames in the calm parts. Around 0.5 is clean, above 1.5 is visible.</summary>
    public double Grain => _grainPerFrame.Count == 0 ? 0 : _grainPerFrame.Order().ElementAt(_grainPerFrame.Count / 2);

    /// <summary>How much the overall brightness jumps from frame to frame, in percent.</summary>
    public double Flicker => _brightness.Count < 2 || AverageBrightness <= 0 ? 0
        : _brightness.Zip(_brightness.Skip(1), (a, b) => Math.Abs(a - b)).Average() / AverageBrightness * 100;

    public string Summary
    {
        get
        {
            double Percent(long n) => _total == 0 ? 0 : (double)n / _total * 100;
            return string.Create(CultureInfo.InvariantCulture,
                $"Measured over {Frames} frames of video: average brightness {AverageBrightness:0} of 255, " +
                $"blown-out highlights {Percent(_bright):0.0}%, crushed shadows {Percent(_dark):0.0}%, " +
                $"moving grain {Grain:0.00} (0.5 is clean, above 1.5 is visible), " +
                $"brightness flicker {Flicker:0.00}% per frame (above 1% is visible).");
        }
    }
}
