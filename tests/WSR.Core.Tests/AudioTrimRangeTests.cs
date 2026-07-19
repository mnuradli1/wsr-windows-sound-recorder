using WSR.Core.Models;

namespace WSR.Core.Tests;

public sealed class AudioTrimRangeTests
{
    [Theory]
    [InlineData(-4, 150, 60, 0, 60)]
    [InlineData(15, 90, 60, 15, 60)]
    [InlineData(50, 20, 60, 50, 50)]
    [InlineData(10, 0, 60, 10, 60)]
    [InlineData(double.NaN, double.PositiveInfinity, 60, 0, 60)]
    [InlineData(5, 10, double.NaN, 0, 0)]
    public void Normalize_ClampsUserValuesToRecording(
        double start,
        double end,
        double duration,
        double expectedStart,
        double expectedEnd)
    {
        var range = AudioTrimRange.Normalize(start, end, duration);

        Assert.Equal(expectedStart, range.StartSeconds);
        Assert.Equal(expectedEnd, range.EndSeconds);
    }

    [Theory]
    [InlineData(0, 60, 60, false)]
    [InlineData(0.01, 59.91, 60, false)]
    [InlineData(0.02, 60, 60, true)]
    [InlineData(0, 59.89, 60, true)]
    [InlineData(0, 0, 0, false)]
    public void IsActive_UsesUiTolerances(
        double start,
        double end,
        double duration,
        bool expected)
    {
        var range = new AudioTrimRange(start, end);

        Assert.Equal(expected, range.IsActive(duration));
    }

    [Fact]
    public void Duration_NonFiniteRawRangeIsSafelyEmpty()
    {
        var range = new AudioTrimRange(double.NegativeInfinity, double.PositiveInfinity);

        Assert.True(range.IsEmpty);
        Assert.Equal(0, range.DurationSeconds);
    }
}
