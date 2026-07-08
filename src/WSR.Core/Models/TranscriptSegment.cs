namespace WSR.Core.Models;

public sealed class TranscriptSegment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Speaker { get; set; } = "";
    public double? StartTime { get; set; }
    public double? EndTime { get; set; }
    public string Text { get; set; } = "";
}

