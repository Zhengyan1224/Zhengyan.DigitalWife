using System.Numerics;

namespace Zhengyan.DigitalWife.Mmd.Game.Components;

internal readonly record struct ParticleSpawnSettings(
    Vector3 HalfExtents, Vector3 BaseVelocity, Vector3 VelocityJitter, Vector3 Acceleration,
    float MinLifetime, float MaxLifetime, float MinSize, float MaxSize, float MinRotationSpeed, float MaxRotationSpeed);

internal struct ParticleState
{
    public Vector3 Position;
    public Vector3 Velocity;
    public float Age;
    public float Lifetime;
    public float Size;
    public float Rotation;
    public float RotationSpeed;

    public readonly bool IsAlive => Lifetime > 0.0f && Age < Lifetime;

    public void Respawn(in ParticleSpawnSettings settings, Vector3 origin, Random random, bool randomizeAge)
    {
        Lifetime = NextRange(random, settings.MinLifetime, settings.MaxLifetime);
        Age = randomizeAge ? NextRange(random, 0.0f, Lifetime) : 0.0f;
        Size = NextRange(random, settings.MinSize, settings.MaxSize);
        Rotation = NextRange(random, -MathF.PI, MathF.PI);
        RotationSpeed = NextRange(random, settings.MinRotationSpeed, settings.MaxRotationSpeed);
        Position = origin + NextOffset(random, settings.HalfExtents);
        Velocity = settings.BaseVelocity + NextOffset(random, settings.VelocityJitter);

        if (Age > 0.0f)
        {
            Position += Velocity * Age + settings.Acceleration * (0.5f * Age * Age);
            Velocity += settings.Acceleration * Age;
        }
    }

    public bool Advance(float deltaSeconds, Vector3 acceleration)
    {
        Age += deltaSeconds;
        if (Age >= Lifetime)
        {
            return false;
        }

        Velocity += acceleration * deltaSeconds;
        Position += Velocity * deltaSeconds;
        Rotation += RotationSpeed * deltaSeconds;
        return true;
    }

    public void Kill()
    {
        Age = Lifetime;
        Position = new Vector3(999999.0f, 999999.0f, 999999.0f);
        Velocity = Vector3.Zero;
        Size = 0.0f;
    }

    public readonly float GetCollisionRadius(float startSizeScale, float endSizeScale, float widthScale, float heightScale)
    {
        float lifeT = Math.Clamp(Age / Lifetime, 0.0f, 1.0f);
        float size = Size * (startSizeScale + (endSizeScale - startSizeScale) * lifeT);
        return MathF.Max(MathF.Abs(size * widthScale), MathF.Abs(size * heightScale)) * 0.5f;
    }

    private static Vector3 NextOffset(Random random, Vector3 extent) => new(
        NextRange(random, -extent.X, extent.X),
        NextRange(random, -extent.Y, extent.Y),
        NextRange(random, -extent.Z, extent.Z));

    private static float NextRange(Random random, float min, float max)
        => min + ((max - min) * (float)random.NextDouble());
}
