using System;

namespace ReTrak.Model;

internal sealed class PlaybackState
{
    public bool IsPaused { get; set; } = false;

    public long PlaybackPositionTicks { get; set; } = 0L;

    public Guid? StoppedItemId { get; set; }

    public DateTime PlaybackTime { get; set; } = DateTime.UtcNow;
}
