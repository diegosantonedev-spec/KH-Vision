namespace KHvision.Engine.Audio;

/// <summary>
/// Limiter di sicurezza broadcast (soft-brickwall a -1.0 dBFS) per il bus PGM Master.
/// Impedisce qualsiasi clipping digitale verso l'impianto PA di sala con zero allocazioni sul thread audio.
/// </summary>
public sealed class MasterSafetyLimiter
{
    private const float ActivityHoldSeconds = 0.35f;

    private double _ceilingDb = -1.0;
    private volatile float _ceilingLinear = 0.8912509f; // -1.0 dBFS esatti (10^(-1/20))
    private float _currentGain = 1.0f;
    private float _activityHoldTimer;
    private volatile bool _isLimiting;

    public bool IsLimiting => _isLimiting;
    public double CeilingDb => Volatile.Read(ref _ceilingDb);

    public void SetCeilingDb(double ceilingDb)
    {
        double clamped = Math.Clamp(ceilingDb, -6.0, -0.1);
        float linear = MathF.Pow(10.0f, (float)(clamped / 20.0));
        Volatile.Write(ref _ceilingDb, clamped);
        _ceilingLinear = linear;
    }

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

        float ceilingLinear = _ceilingLinear;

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
            float desiredGain = peak > ceilingLinear ? (ceilingLinear / peak) : 1.0f;

            if (desiredGain < _currentGain)
            {
                _currentGain = attackCoeff * _currentGain + (1.0f - attackCoeff) * desiredGain;
                triggeredInBlock = true;
            }
            else
            {
                _currentGain = releaseCoeff * _currentGain + (1.0f - releaseCoeff) * desiredGain;
            }

            // Hard safety ceiling finale contro eventuali transienti sub-millisecondo
            float outL = Math.Clamp(l * _currentGain, -ceilingLinear, ceilingLinear);
            float outR = Math.Clamp(r * _currentGain, -ceilingLinear, ceilingLinear);

            if (MathF.Abs(l * _currentGain) > ceilingLinear || MathF.Abs(r * _currentGain) > ceilingLinear)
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
