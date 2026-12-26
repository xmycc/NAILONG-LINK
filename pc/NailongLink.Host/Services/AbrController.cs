namespace NailongLink.Host.Services;

/// <summary>
/// Simple delay-gradient + loss Adaptive Bitrate (ABR) controller for Remote mode.
/// </summary>
public sealed class AbrController
{
    public int MinBitrateKbps { get; set; } = 4000;
    public int MaxBitrateKbps { get; set; } = 25000;
    public int CurrentBitrateKbps { get; private set; } = 12000;

    private double _baselineRttMs = -1;
    private int _cleanTicks = 0;

    public void Reset(int startKbps, int minKbps = 4000, int maxKbps = 25000)
    {
        MinBitrateKbps = minKbps;
        MaxBitrateKbps = maxKbps;
        CurrentBitrateKbps = Math.Clamp(startKbps, minKbps, maxKbps);
        _baselineRttMs = -1;
        _cleanTicks = 0;
    }

    /// <summary>
    /// Returns true if bitrate changed and encoder should be reconfigured.
    /// </summary>
    public bool OnFeedback(double rttMs, double lossPermille, double jitterMs, out int newBitrateKbps)
    {
        int prev = CurrentBitrateKbps;

        if (rttMs > 0)
        {
            if (_baselineRttMs < 0 || rttMs < _baselineRttMs)
                _baselineRttMs = rttMs;
            else
                _baselineRttMs = _baselineRttMs * 0.995 + rttMs * 0.005;
        }

        double queuingDelay = (_baselineRttMs > 0 && rttMs > 0) ? Math.Max(0, rttMs - _baselineRttMs) : 0;

        if (lossPermille >= 30 || queuingDelay >= 60 || jitterMs >= 35)
        {
            // Severe congestion — fast multiplicative decrease
            CurrentBitrateKbps = (int)(CurrentBitrateKbps * 0.72);
            _cleanTicks = 0;
        }
        else if (lossPermille >= 10 || queuingDelay >= 30)
        {
            // Moderate congestion — gentle backoff
            CurrentBitrateKbps = (int)(CurrentBitrateKbps * 0.88);
            _cleanTicks = 0;
        }
        else
        {
            // Clean link — additive ramp-up
            _cleanTicks++;
            if (_cleanTicks >= 2)
            {
                CurrentBitrateKbps += 1000;
                _cleanTicks = 0;
            }
        }

        CurrentBitrateKbps = Math.Clamp(CurrentBitrateKbps, MinBitrateKbps, MaxBitrateKbps);
        newBitrateKbps = CurrentBitrateKbps;
        return newBitrateKbps != prev;
    }
}
