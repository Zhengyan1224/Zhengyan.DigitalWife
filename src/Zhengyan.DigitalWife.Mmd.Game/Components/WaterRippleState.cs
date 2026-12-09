using System.Numerics;

namespace Zhengyan.DigitalWife.Mmd.Game.Components;

internal struct WaterRippleState
{
    internal const int Capacity = 48;

    public bool Active;
    public bool IsParticle;
    public Vector3 Center;
    public float Age;
    public float Radius;
    public float Strength;

    internal static void Add(Span<WaterRippleState> ripples, Vector3 worldPosition, float radius,
        float strength, float mergeDistance, bool isParticle)
    {
        float effectiveMergeDistance = mergeDistance < 0.0f
            ? MathF.Max(radius * 1.25f, 0.45f)
            : mergeDistance;

        if (effectiveMergeDistance > 0.0001f)
        {
            int nearestIndex = -1;
            float nearestDistanceSquared = float.MaxValue;
            for (int i = 0; i < ripples.Length; i++)
            {
                if (!ripples[i].Active || ripples[i].IsParticle != isParticle)
                {
                    continue;
                }

                float distanceSquared = Vector3.DistanceSquared(ripples[i].Center, worldPosition);
                if (distanceSquared <= effectiveMergeDistance * effectiveMergeDistance && distanceSquared < nearestDistanceSquared)
                {
                    nearestDistanceSquared = distanceSquared;
                    nearestIndex = i;
                }
            }

            if (nearestIndex >= 0)
            {
                ref WaterRippleState ripple = ref ripples[nearestIndex];
                ripple.Center = Vector3.Lerp(ripple.Center, worldPosition, 0.5f);
                ripple.Age = 0.0f;
                ripple.Radius = MathF.Max(ripple.Radius, MathF.Max(0.001f, radius));
                ripple.Strength = Math.Clamp(MathF.Max(ripple.Strength * 0.8f, strength), 0.0f, 4.0f);
                return;
            }
        }

        int targetIndex = -1;
        float oldestAge = float.MinValue;
        bool hasParticleCandidate = false;
        for (int i = 0; i < ripples.Length; i++)
        {
            if (!ripples[i].Active)
            {
                targetIndex = i;
                oldestAge = float.MaxValue;
                break;
            }

            // Rain may replace older rain, but never a character/script ripple.
            // New character ripples prefer replacing rain when the fixed-size pool is full.
            if (isParticle && !ripples[i].IsParticle) continue;
            if (!isParticle && ripples[i].IsParticle && !hasParticleCandidate)
            {
                hasParticleCandidate = true;
                targetIndex = -1;
                oldestAge = float.MinValue;
            }
            if (hasParticleCandidate && !ripples[i].IsParticle) continue;
            if (ripples[i].Age > oldestAge)
            {
                oldestAge = ripples[i].Age;
                targetIndex = i;
            }
        }

        if (targetIndex < 0) return;
        ripples[targetIndex] = new WaterRippleState
        {
            Active = true,
            IsParticle = isParticle,
            Center = worldPosition,
            Age = 0.0f,
            Radius = MathF.Max(0.001f, radius),
            Strength = Math.Clamp(strength, 0.0f, 4.0f)
        };
    }

    internal static void Advance(Span<WaterRippleState> ripples, float deltaSeconds, float lifetimeSeconds)
    {
        float lifetime = Math.Max(0.05f, lifetimeSeconds);
        for (int i = 0; i < ripples.Length; i++)
        {
            if (!ripples[i].Active)
            {
                continue;
            }

            ripples[i].Age += deltaSeconds;
            if (ripples[i].Age > lifetime || ripples[i].Strength <= 0.001f)
            {
                ripples[i].Active = false;
            }
        }
    }
}
