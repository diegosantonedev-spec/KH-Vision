namespace KHvision.Engine.Audio;

/// <summary>
/// Limiter di sicurezza broadcast (soft-brickwall a -1.0 dBFS) per il bus PGM Master.
/// Impedisce qualsiasi clipping digitale verso l'impianto PA di sala con zero allocazioni sul thread audio.
/// </summary>
public sealed class MasterSafetyLimiter
{
    private const float CeilingLinear = 0.8912509f; // -1.0 dBFS esatti (10^(-1/20))
    private const float ActivityHoldSeconds = 0.35f;

    private float _currentGain = 1.0f;
    private float _activityHoldTimer;
    private volatile bool _isLimiting;

    public bool IsLimiting => _isLimiting;

    public void Reset()
    {
        _currentGain = 1.0f;
        _activityHoldTimer = 0.0f;
        _isLimiting = false;
    }

    public void ProcessInPlace(float[] buffer, int offset, int sampleCount, int sampleRate)
    {
        int frames = sampleCount / 2;
        if (frames <= 0 || sampleRate <= 0)
        {
            return;
        }

        // Attack velocissimo (~0.3ms), release morbido (~85ms) per assenza di pumping
        float attackCoeff = MathF.Exp(-1.0f / (sampleRate * 0.0003f));
        float releaseCoeff = MathF.Exp(-1.0f / (sampleRate * 0.085f));
        bool triggeredInBlock = false;

        for (int i = 0; i < frames; i++)
        {
            int idx = offset + i * 2;
            float l = buffer[idx];
            float r = buffer[idx + 1];

            float peak = MathF.Max(MathF.Abs(l), MathF.Abs(r));
            float desiredGain = peak > CeilingLinear ? (CeilingLinear / peak) : 1.0f;

            if (desiredGain < _currentGain)
            {
                _currentGain = attackCoeff * _currentGain + (1.0f - attackCoeff) * desiredGain;
                triggeredInBlock = true;
            }
            else
            {
                _currentGain = releaseCoeff * _currentGain + (1.0f - releaseCoeff) * desiredGain;
            }

            // Hard safety ceiling finale a -1.0 dBFS contro eventuali transienti sub-millisecondo
            float outL = Math.Clamp(l * _currentGain, -CeilingLinear, CeilingLinear);
            float outR = Math.Clamp(r * _currentGain, -CeilingLinear, CeilingLinear);

            if (MathF.Abs(l * _currentGain) > CeilingLinear || MathF.Abs(r * _currentGain) > CeilingLinear)
            {
                triggeredInBlock = true;
            }

            buffer[idx] = outL;
            buffer[idx + 1] = outR;
        }

        float blockSeconds = frames / (float)sampleRate;
        if (triggeredInBlock || _currentGain < 0.995f)
        {
            _activityHoldTimer = ActivityHoldSeconds;
            _isLimiting = true;
        }
        else if (_activityHoldTimer > 0.0f)
        {
            _activityHoldTimer = MathF.Max(0.0f, _activityHoldTimer - blockSeconds);
            _isLimiting = _activityHoldTimer > 0.0f;
        }
        else
        {
            _isLimiting = false;
        }
    }
}
