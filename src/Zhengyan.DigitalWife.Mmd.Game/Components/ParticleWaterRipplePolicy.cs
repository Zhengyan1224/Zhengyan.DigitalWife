using System.Numerics;

namespace Zhengyan.DigitalWife.Mmd.Game.Components;

/// <summary>Water contact rules for particles in the native players and editor.</summary>
public static class ParticleWaterRipplePolicy
{
    public static bool IsRippleContact(ParticleCollisionSample sample, Vector3 waterPosition, float waterSize, float interactionRadius)
        => ParticleWaterContact.IsRippleContact(sample.Position - waterPosition, sample.Radius, waterSize, interactionRadius);

    public static string BuildKey(string waterId, string particleSystemId, int particleIndex)
        => $"{waterId}:{particleSystemId}:particle:{particleIndex}";

    public static bool IsSurfaceContact(ParticleCollisionSample sample, float surfaceHeight, float interactionRadius)
        => ParticleWaterContact.IsSurfaceContact(sample.Position.Y - surfaceHeight, sample.Radius, interactionRadius);
}
