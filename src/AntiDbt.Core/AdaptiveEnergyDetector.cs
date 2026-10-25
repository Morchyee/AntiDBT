namespace AntiDbt.Core;

// Model-free adaptive RMS energy detector for streaming audio.
// Uses an EWMA noise floor estimate, onset/offset hysteresis, and hangover frames.
// Audio PCM samples are strictly preserved; this detector only flags frame-level silence.
public sealed class AdaptiveEnergyDetector
{
    private readonly double _baseThreshold;
    private readonly int _hangoverLimit;
    private double _noiseFloor;
    private int _hangoverRemaining;
    private bool _inSpeech;

    public AdaptiveEnergyDetector(
        double baseThreshold = 0.008,
        double initialNoiseFloor = 0.003,
        int hangoverFrames = 3)
    {
        _baseThreshold = Math.Clamp(baseThreshold, 0.0001, 0.1);
        _noiseFloor = Math.Clamp(initialNoiseFloor, 0.0005, 0.05);
        _hangoverLimit = Math.Max(0, hangoverFrames);
    }

    public double NoiseFloor => _noiseFloor;
    public bool InSpeech => _inSpeech;

    // Process a frame (e.g. 20ms of audio, 320 samples). Returns true if the frame is considered silent.
    public bool ProcessFrame(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return true;
        double sumSquare = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            sumSquare += samples[i] * samples[i];
        }
        double rms = Math.Sqrt(sumSquare / samples.Length);
        return ProcessRms(rms);
    }

    public bool ProcessRms(double rms)
    {
        // Hysteresis thresholds:
        // Onset: higher threshold to enter speech from silence (noise floor * 2.5, bounded by baseThreshold)
        // Offset: lower threshold to drop out of speech to silence (noise floor * 1.5, bounded by 0.7 * baseThreshold)
        double onsetThreshold = Math.Max(_baseThreshold, _noiseFloor * 2.5);
        double offsetThreshold = Math.Max(_baseThreshold * 0.7, _noiseFloor * 1.5);

        if (_inSpeech)
        {
            if (rms < offsetThreshold)
            {
                if (_hangoverRemaining > 0)
                {
                    _hangoverRemaining--;
                    // Still within hangover window, treat as speech
                    return false;
                }
                _inSpeech = false;
            }
            else
            {
                _hangoverRemaining = _hangoverLimit;
            }
        }
        else
        {
            if (rms >= onsetThreshold)
            {
                _inSpeech = true;
                _hangoverRemaining = _hangoverLimit;
            }
            else
            {
                // Update noise floor EWMA during silence
                const double alpha = 0.05;
                _noiseFloor = Math.Clamp(_noiseFloor * (1.0 - alpha) + rms * alpha, 0.0005, 0.05);
            }
        }

        return !_inSpeech;
    }

    public void Reset()
    {
        _inSpeech = false;
        _hangoverRemaining = 0;
    }
}
