using System.Numerics;

namespace Zhengyan.DigitalWife.Mmd.Game.Components;

internal static class ParticleWaterContact
{
    public static bool IsRippleContact(Vector3 local, float particleRadius, float waterSize, float interactionRadius)
    {
        float verticalReach = Math.Max(interactionRadius, 0.05f) + particleRadius;
        // The ripple footprint is defined in world space independently of the scaled water mesh.
        float regionRadius = Math.Max(waterSize, 0.1f) * 0.5f;
        return MathF.Abs(local.Y) <= verticalReach
            && local.X * local.X + local.Z * local.Z <= regionRadius * regionRadius;
    }

    public static bool IsSurfaceContact(float distance, float particleRadius, float interactionRadius)
        => distance <= particleRadius && distance >= -(Math.Max(interactionRadius, 0.05f) + particleRadius);
}
