namespace ScreenCheat;

/// <summary>How a built-in cat stands in one frame. Everything is relative to its feet, which stay put.</summary>
/// <param name="StretchY">Height multiplier (1 = as drawn), growing up from the feet.</param>
/// <param name="StretchX">Width multiplier, about the middle.</param>
/// <param name="Shear">How far the top leans right, per unit of height (negative leans left).</param>
/// <param name="Lift">How far the feet are off the floor, in logical pixels.</param>
/// <param name="EyesClosed">0 = open, 1 = shut.</param>
/// <param name="DozeSeconds">How long it has been asleep, or -1 when awake.</param>
internal readonly record struct CatPose(float StretchY, float StretchX, float Shear, float Lift, float EyesClosed, double DozeSeconds);

/// <summary>Which whole-picture reactions a cat uses. The desk cat answers with its paws instead, and its desk must not squash, lean or hop.</summary>
/// <param name="Squash">Keys and clicks press it down; keys also tip it left and right.</param>
/// <param name="Lean">It leans towards the cursor.</param>
/// <param name="Hop">It hops when woken.</param>
internal sealed record CatStyle(bool Squash, bool Lean, bool Hop)
{
    public static readonly CatStyle WholePicture = new(Squash: true, Lean: true, Hop: true);
    public static readonly CatStyle BreathOnly = new(Squash: false, Lean: false, Hop: false);
}

/// <summary>
/// How a built-in cat moves: a small, slow breath; a press and spring-back for every key or click
/// (keys also tip it left and right in turn, like two paws typing); a lean towards the cursor while
/// the mouse moves; and after a minute without input, a doze it wakes from with a hop. Plain state:
/// <see cref="CatPet"/> advances it once a frame and draws the pose.
/// </summary>
internal sealed class CatMotion
{
    // Breathing grows the cat taller from the feet over InhaleShare of a cycle, settles it back over
    // ExhaleShare and rests for the remainder. Each cycle's length varies a little so it never ticks.
    private const double BreathPeriod = 3.6, DozeBreathPeriod = 5.6, BreathVariation = 0.08;
    private const double InhaleShare = 0.4, ExhaleShare = 0.45;
    private const float BreathStretch = 0.012f, DozeBreathStretch = 0.018f;

    // Pressing: a damped spring on how far the cat is squashed down, as a share of its height. A
    // kick of 1 squashes it by about 2% within 45 ms; it is back in 0.1 s and bounces a little.
    private const float PressFrequency = 4.5f, PressDamping = 0.42f;
    private const float KeyKick = 1.05f, ClickKick = 1.9f, LandingKick = 1.6f;
    private const float PressMin = -0.02f, PressMax = 0.05f;
    private const float PressWiden = 0.35f; // squashed down, it spreads a little sideways

    // Typing tips it left and right in turn: a second spring on the lean.
    private const float TipFrequency = 3.5f, TipDamping = 0.5f, TipKick = 0.48f;

    // Watching the cursor: leans up to MaxLean, about half of that LeanReach logical pixels to the side.
    private const float MaxLean = 0.028f, LeanReach = 115f;
    private const double WatchFor = 2; // seconds after the cursor stops before it looks away
    private const float FollowTime = 0.18f, ReturnTime = 0.6f;

    private const double DozeAfter = 60, FallAsleepTime = 1.2;
    private const double HopTime = 0.34;
    private const float HopHeight = 4.5f;

    private const double MaxStep = 0.1; // longest gap integrated at once, e.g. after the window was hidden
    private const double SpringStep = 0.004;
    private const float Settled = 0.0005f;

    private readonly CatStyle _style;
    private readonly Random _random = new(7);
    private double _time = double.NaN;
    private double _breathPhase, _cycleScale = 1;
    private float _press, _pressVelocity, _tip, _tipVelocity, _lean, _leanTarget;
    private int _tipSide = 1;
    private double _lastActivity, _lastCursorMove = double.NegativeInfinity;
    private double _asleepAt = double.NaN, _hopAt = double.NaN;

    public CatMotion(CatStyle style) => _style = style;

    /// <summary>True while it bounces: worth drawing at a higher frame rate.</summary>
    public bool Lively =>
        !double.IsNaN(_hopAt)
        || MathF.Abs(_press) > Settled || MathF.Abs(_pressVelocity) > Settled * 10
        || MathF.Abs(_tip) > Settled || MathF.Abs(_tipVelocity) > Settled * 10;

    private bool Asleep => !double.IsNaN(_asleepAt);

    public void Notice(PetStimulus stimulus, double seconds)
    {
        _lastActivity = seconds;
        if (stimulus == PetStimulus.Shown)
        {
            // Just (re)appeared: awake, and not landing a hop it was in when it was hidden.
            _asleepAt = double.NaN;
            _hopAt = double.NaN;
            return;
        }
        if (Asleep)
        {
            Wake(seconds);
            return;
        }
        if (!_style.Squash)
            return;
        switch (stimulus)
        {
            case PetStimulus.Key:
                _pressVelocity += KeyKick;
                _tipVelocity += TipKick * _tipSide;
                _tipSide = -_tipSide;
                break;
            case PetStimulus.Click:
                _pressVelocity += ClickKick;
                break;
        }
    }

    /// <summary>The cursor moved; <paramref name="offset"/> is how far right of the cat's middle it is, in logical pixels.</summary>
    public void Watch(float offset, double seconds)
    {
        _lastActivity = seconds;
        _lastCursorMove = seconds;
        if (_style.Lean)
            _leanTarget = MaxLean * offset / MathF.Sqrt(offset * offset + LeanReach * LeanReach * 3);
        if (Asleep)
            Wake(seconds);
    }

    public CatPose Advance(double seconds)
    {
        if (double.IsNaN(_time))
        {
            _time = seconds;
            _lastActivity = seconds;
        }
        double step = Math.Clamp(seconds - _time, 0, MaxStep);
        _time = seconds;

        if (!Asleep && seconds - _lastActivity >= DozeAfter)
            _asleepAt = seconds;
        float drowsy = Asleep ? (float)Ease(Math.Min(1, (seconds - _asleepAt) / FallAsleepTime)) : 0;

        float breath = Breathe(step, drowsy);
        StepSprings(step);
        FollowCursor(step, seconds);
        float lift = Hop(seconds);
        return new CatPose(
            StretchY: 1 + breath - _press,
            StretchX: 1 + _press * PressWiden,
            Shear: _lean + _tip,
            Lift: lift,
            EyesClosed: drowsy,
            DozeSeconds: Asleep ? seconds - _asleepAt : -1);
    }

    /// <summary>Startled awake: eyes open at once, and a hop.</summary>
    private void Wake(double seconds)
    {
        _asleepAt = double.NaN;
        if (_style.Hop)
            _hopAt = seconds;
    }

    /// <summary>How much taller than drawn the cat is now, as a share of its height.</summary>
    private float Breathe(double step, float drowsy)
    {
        double period = Lerp(BreathPeriod, DozeBreathPeriod, drowsy) * _cycleScale;
        _breathPhase += step / period;
        if (_breathPhase >= 1)
        {
            // Wrapping happens during the rest, so a new length never shows as a jump.
            _breathPhase -= Math.Floor(_breathPhase);
            _cycleScale = 1 + (_random.NextDouble() * 2 - 1) * BreathVariation;
        }

        double p = _breathPhase;
        double depth = p < InhaleShare ? Ease(p / InhaleShare)
            : p < InhaleShare + ExhaleShare ? 1 - Ease((p - InhaleShare) / ExhaleShare)
            : 0;
        return (float)depth * (float)Lerp(BreathStretch, DozeBreathStretch, drowsy);
    }

    private void StepSprings(double step)
    {
        for (double left = step; left > 0; left -= SpringStep)
        {
            float h = (float)Math.Min(SpringStep, left);
            Spring(ref _press, ref _pressVelocity, PressFrequency, PressDamping, h);
            Spring(ref _tip, ref _tipVelocity, TipFrequency, TipDamping, h);
            // Many keys at once must not squash it flat or fling it up.
            if (_press > PressMax || _press < PressMin)
            {
                _press = Math.Clamp(_press, PressMin, PressMax);
                _pressVelocity = 0;
            }
        }
    }

    /// <summary>One step of a damped spring pulling <paramref name="x"/> back to 0 (semi-implicit Euler, stable at these step sizes).</summary>
    private static void Spring(ref float x, ref float velocity, float frequency, float damping, float h)
    {
        float w = MathF.Tau * frequency;
        velocity += (-w * w * x - 2 * damping * w * velocity) * h;
        x += velocity * h;
    }

    private void FollowCursor(double step, double seconds)
    {
        bool watching = !Asleep && seconds - _lastCursorMove < WatchFor;
        float target = watching ? _leanTarget : 0;
        float time = watching ? FollowTime : ReturnTime;
        _lean += (target - _lean) * (1 - MathF.Exp(-(float)step / time));
    }

    /// <summary>Height of the wake-up hop, in logical pixels; a squash when it lands.</summary>
    private float Hop(double seconds)
    {
        if (double.IsNaN(_hopAt))
            return 0;
        double t = (seconds - _hopAt) / HopTime;
        if (t < 1)
            return HopHeight * 4 * (float)(t * (1 - t)); // a thrown ball's arc
        _hopAt = double.NaN;
        _pressVelocity += LandingKick;
        return 0;
    }

    /// <summary>0 → 1 with zero speed at both ends.</summary>
    private static double Ease(double x) => (1 - Math.Cos(Math.PI * x)) / 2;

    private static double Lerp(double a, double b, float t) => a + (b - a) * t;
}
