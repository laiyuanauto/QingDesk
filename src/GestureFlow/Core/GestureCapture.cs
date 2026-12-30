namespace GestureFlow.Core;

public enum PointerMessage { Move, RightDown, RightUp, OtherDown }
public readonly record struct CaptureDecision(bool Suppress = false, bool ReplayClick = false, bool Preview = false, bool Complete = false, bool Cancelled = false);

/// <summary>Pure state machine for global input. Native code only maps messages and performs the returned effects.</summary>
public sealed class GestureCapture
{
    private readonly List<StrokePoint> _points = [];
    private bool _started, _cancelled;
    private long _startedAt, _lastPreviewAt;
    public bool IsCapturing { get; private set; }
    public bool HasExpired(long timestampMilliseconds) => IsCapturing && timestampMilliseconds - _startedAt > 15000;
    public StrokePoint[] Snapshot() => _points.ToArray();
    public void Cancel() { if (IsCapturing) _cancelled = true; }
    public void Reset()
    {
        IsCapturing = false;
        _started = false; _cancelled = false;
        _startedAt = 0; _lastPreviewAt = 0;
        _points.Clear();
    }

    public CaptureDecision Process(PointerMessage message, StrokePoint point, long timestampMilliseconds, bool enabled, bool eligibleStart = true, bool escapeHeld = false, double activationDistance = 18)
    {
        var threshold = double.IsFinite(activationDistance) && activationDistance > 2 ? activationDistance : 18;
        if (message == PointerMessage.RightDown)
        {
            // A fresh press is a new stroke even if the preceding release was lost.
            // Discard the abandoned stroke without replaying or executing it.
            Reset();
            if (!enabled || !eligibleStart) return default;
            IsCapturing = true;
            _startedAt = timestampMilliseconds; _lastPreviewAt = timestampMilliseconds - 16;
            _points.Add(point);
            return new(Suppress: true);
        }
        if (!IsCapturing) return default;
        if (!enabled || escapeHeld || HasExpired(timestampMilliseconds) || message == PointerMessage.OtherDown) _cancelled = true;
        if (message == PointerMessage.Move)
        {
            AddPoint(point);
            _started |= _points[0].DistanceTo(point) >= threshold;
            if (!_cancelled && _started && timestampMilliseconds - _lastPreviewAt >= 16)
            {
                _lastPreviewAt = timestampMilliseconds;
                return new(Preview: true);
            }
        }
        else if (message == PointerMessage.RightUp)
        {
            AddPoint(point);
            _started |= _points[0].DistanceTo(point) >= threshold;
            IsCapturing = false;
            if (!_started && !_cancelled) return new(Suppress: true, ReplayClick: true);
            return new(Suppress: true, Complete: true, Cancelled: _cancelled);
        }
        return default;
    }

    private void AddPoint(StrokePoint point)
    {
        if (_points[^1].DistanceTo(point) < 2) return;
        if (_points.Count >= 10000) { _cancelled = true; return; }
        _points.Add(point);
    }
}
