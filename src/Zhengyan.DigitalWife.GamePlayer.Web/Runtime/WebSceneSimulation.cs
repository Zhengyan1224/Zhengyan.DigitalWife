using System.Numerics;
using Zhengyan.DigitalWife.GamePlayer.Runtime;
using Zhengyan.DigitalWife.GameProjects;
using Zhengyan.DigitalWife.Mmd.Game.Components;

namespace Zhengyan.DigitalWife.GamePlayer.Web.Runtime;

public sealed record WebRipple(float[] Center, float Age, float Radius, float Strength);
public sealed record WebParticleBatch(string Id, string TextureUri, string TexturePreset, string BlendMode,
    bool UseTextureColor, bool CastShadows, IReadOnlyList<WebParticleVertex> Vertices);
public sealed record WebParticleVertex(float[] Position, float[] Color, float[] Size, float Rotation, float[] Velocity, bool VelocityAligned);

public sealed class WebSceneSimulation
{
    private sealed class Emitter(int count, Vector3 position)
    {
        public ParticleState[] Particles { get; } = new ParticleState[count];
        public Vector3 Position { get; set; } = position;
    }

    private readonly Dictionary<string, Emitter> _emitters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WaterRippleState[]> _ripples = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, float> _lastContact = new(StringComparer.OrdinalIgnoreCase);
    private readonly Random _random = new(1729);
    public float Time { get; private set; }

    public void Update(RuntimeScene scene, float delta)
    {
        delta = Math.Max(delta, 0);
        Time += delta;
        foreach (RuntimeEntity entity in scene.ParticleSystems)
        {
            var settings = entity.Definition.Particle;
            int count = Math.Clamp(settings.ParticleCount, 0, 100000);
            Vector3 position = entity.Position;
            ParticleSpawnSettings spawn = new(settings.SpawnBoxHalfExtents.ToVector3(), settings.BaseVelocity.ToVector3(),
                settings.VelocityJitter.ToVector3(), settings.Acceleration.ToVector3(),
                settings.MinLifetime, settings.MaxLifetime, settings.MinSize, settings.MaxSize,
                settings.MinRotationSpeedRadians, settings.MaxRotationSpeedRadians);

            if (!_emitters.TryGetValue(entity.Id, out var emitter) || emitter.Particles.Length != count)
            {
                emitter = new Emitter(count, position);
                _emitters[entity.Id] = emitter;
                foreach (ref ParticleState particle in emitter.Particles.AsSpan())
                    particle.Respawn(spawn, position, _random, settings.RandomizeInitialAge);
            }
            else if (position != emitter.Position)
            {
                Vector3 offset = position - emitter.Position;
                foreach (ref ParticleState particle in emitter.Particles.AsSpan())
                    particle.Position += offset;
                emitter.Position = position;
            }

            float dt = delta * Math.Clamp(settings.SimulationSpeed, 0, 10);
            if (!entity.IsPlaying || dt <= 0)
                continue;

            foreach (ref ParticleState particle in emitter.Particles.AsSpan())
            {
                Vector3 previous = particle.Position;
                if (!particle.Advance(dt, spawn.Acceleration))
                {
                    particle.Respawn(spawn, position, _random, randomizeAge: false);
                    continue;
                }

                if (settings.EnableColliderCollision)
                {
                    Vector3 movement = particle.Position - previous;
                    if (movement.LengthSquared() > 1e-8f && scene.Physics.Raycast(new(previous, movement), out var hit, movement.Length(), entity))
                    {
                        Vector3 normal = previous - hit.Point;
                        normal = normal.LengthSquared() > 1e-8f ? Vector3.Normalize(normal) : Vector3.UnitY;
                        particle.Position = hit.Point + normal * .01f;
                        particle.Velocity = Vector3.Reflect(particle.Velocity, normal) * Math.Clamp(settings.CollisionBounce, 0, 1);
                        particle.Velocity *= Math.Clamp(settings.CollisionDamping, 0, 1);
                        if (settings.KillOnColliderContact) particle.Kill();
                    }
                }
            }
        }
        foreach (var water in scene.WaterSurfaces)
        {
            var settings = water.Definition.Water;
            if (!_ripples.TryGetValue(water.Id, out var ripples))
                _ripples[water.Id] = ripples = new WaterRippleState[WaterRippleState.Capacity];
            if (water.IsPlaying)
                WaterRippleState.Advance(ripples, delta, settings.RippleLifetimeSeconds);
            if (!settings.EnableInteraction) continue;
            foreach (var entity in scene.Entities.Where(e => e.Id != water.Id && !e.IsParticleSystem))
            foreach (var collider in RuntimePhysics.CreateColliders(entity))
            {
                if (collider.Shape == "mesh") continue;
                Vector3 center = collider.Shape == "box" ? collider.Box.Center : collider.Capsule.Center;
                float radius = collider.Shape == "box" ? collider.Box.HalfExtents.Length()
                    : collider.Capsule.Radius + Vector3.Distance(collider.Capsule.Start, collider.Capsule.End) * .5f;
                if (TrySurfaceHeight(water, center, Time, out float height) && MathF.Abs(center.Y - height) <= radius)
                    Contact(water, $"{entity.Id}:{collider.Id}", new(center.X, height, center.Z), false, .35f);
            }
            Vector3 waterPosition = water.Position;
            Vector3 scale = water.Scale;
            float halfSize = Math.Max(.1f, settings.Size) * MathF.Max(MathF.Abs(scale.X), MathF.Abs(scale.Z));
            foreach (RuntimeEntity entity in scene.ParticleSystems.Where(e => e.EnableWaterInteraction))
            {
                if (!_emitters.TryGetValue(entity.Id, out var emitter)) continue;
                ParticleEntitySettings particleSettings = entity.Definition.Particle;
                ParticleState[] particles = emitter.Particles;
                for (int i = 0; i < particles.Length; i++)
                {
                    ref ParticleState particle = ref particles[i];
                    if (!particle.IsAlive) continue;
                    Vector3 position = particle.Position;
                    Vector3 local = position - waterPosition;
                    if (MathF.Abs(local.X) > halfSize || MathF.Abs(local.Z) > halfSize)
                        continue;

                    float radius = particle.GetCollisionRadius(particleSettings.StartSizeScale, particleSettings.EndSizeScale,
                        particleSettings.WidthScale, particleSettings.HeightScale);
                    if (radius <= 0.0001f || !TrySurfaceHeight(water, position, Time, out float height))
                        continue;

                    if (ParticleWaterContact.IsRippleContact(local, radius, settings.Size, settings.InteractionRadius))
                        Contact(water, $"{entity.Id}:particle:{i}", new(position.X, height, position.Z),
                            true, settings.ParticleRippleMinIntervalSeconds);

                    if (entity.KillOnWaterContact && ParticleWaterContact.IsSurfaceContact(position.Y - height, radius, settings.InteractionRadius))
                        particle.Kill();
                }
            }
        }
    }

    private void Contact(RuntimeEntity water, string id, Vector3 position, bool particle, float interval)
    {
        string key = water.Id + ":" + id;
        if (_lastContact.TryGetValue(key, out float last) && Time - last < Math.Max(interval, 0)) return;
        _lastContact[key] = Time;
        var settings = water.Definition.Water;
        WaterRippleState.Add(_ripples[water.Id], position, settings.InteractionRadius, settings.InteractionStrength,
            particle ? settings.ParticleRippleMergeDistance : -1.0f, particle);
    }

    public IReadOnlyList<WebRipple> GetRipples(string id) => _ripples.TryGetValue(id, out var list)
        ? list.Where(r => r.Active).Select(r => new WebRipple([r.Center.X, r.Center.Y, r.Center.Z], r.Age, r.Radius, r.Strength)).ToArray() : [];

    public IReadOnlyList<WebParticleBatch> GetParticles(RuntimeScene scene, Func<string?, string> texture)
        => scene.ParticleSystems.Where(entity => entity.Visible && entity.IsPlaying).Select(entity =>
        {
            var s = entity.Definition.Particle;
            bool velocityAligned = s.OrientationMode.Trim().Equals("velocityAligned", StringComparison.OrdinalIgnoreCase)
                || s.OrientationMode.Trim().Equals("velocity_aligned", StringComparison.OrdinalIgnoreCase);
            var vertices = (_emitters.GetValueOrDefault(entity.Id)?.Particles ?? []).Where(p => p.IsAlive).Select(p =>
            {
                float t = Math.Clamp(p.Age / p.Lifetime, 0, 1);
                Vector4 color = Vector4.Lerp(s.StartColor.ToVector4(), s.EndColor.ToVector4(), t);
                color.W *= Math.Clamp(s.Opacity, 0, 1);
                float size = p.Size * float.Lerp(s.StartSizeScale, s.EndSizeScale, t);
                return new WebParticleVertex([p.Position.X, p.Position.Y, p.Position.Z], [color.X, color.Y, color.Z, color.W],
                    [size * s.WidthScale, size * s.HeightScale], p.Rotation,
                    [p.Velocity.X, p.Velocity.Y, p.Velocity.Z], velocityAligned);
            }).ToArray();
            return new WebParticleBatch(entity.Id, texture(s.TexturePath), s.TexturePreset, s.BlendMode, s.UseTextureColor, s.CastShadows, vertices);
        }).ToArray();

    public static bool TrySurfaceHeight(RuntimeEntity entity, Vector3 world, float time, out float height)
    {
        height = 0;
        if (!Matrix4x4.Invert(entity.TransformMatrix, out var inverse)) return false;
        Vector3 local = Vector3.Transform(world, inverse);
        float half = Math.Max(.1f, entity.Definition.Water.Size);
        if (MathF.Abs(local.X) > half || MathF.Abs(local.Z) > half) return false;
        EvaluateWaves(entity.Definition.Water, local.X, local.Z, time, out var displacement, out _);
        height = Vector3.Transform(new Vector3(local.X, 0, local.Z) + displacement, entity.TransformMatrix).Y;
        return true;
    }

    public static void EvaluateWaves(WaterSurfaceSettings s, float x, float z, float time, out Vector3 displacement, out Vector3 normal)
    {
        displacement = Vector3.Zero; Vector2 gradient = Vector2.Zero;
        if (s.GerstnerWavesEnabled)
        for (int i = 0; i < Math.Clamp(s.GerstnerWaveCount, 1, 4); i++)
        {
            float angle = s.GerstnerDirectionDegrees * MathF.PI / 180 + (i - 1.5f) * .75f;
            Vector2 direction = new(MathF.Cos(angle), MathF.Sin(angle));
            float amplitude = Math.Max(s.GerstnerAmplitude, 0) * MathF.Pow(.55f, i);
            float k = MathF.Tau / Math.Max(.1f, s.GerstnerWavelength / (1 + i * .55f));
            float phase = k * (direction.X * x + direction.Y * z - Math.Max(s.GerstnerSpeed, 0) * (1 + i * .18f) * time);
            float horizontal = Math.Clamp(s.GerstnerSteepness, 0, 1) * amplitude * MathF.Cos(phase);
            displacement += new Vector3(direction.X * horizontal, amplitude * MathF.Sin(phase), direction.Y * horizontal);
            gradient += direction * amplitude * k * MathF.Cos(phase);
        }
        normal = Vector3.Normalize(new(-gradient.X, 1, -gradient.Y));
    }

    public static WebPmxMesh CreateWaterMesh(WaterSurfaceSettings s)
    {
        int n = Math.Clamp(s.GerstnerMeshResolution, 8, 256), count = (n + 1) * (n + 1);
        float half = Math.Max(.1f, s.Size);
        float size = half * 2;
        float[] positions = new float[count * 3], normals = new float[count * 3], uvs = new float[count * 2];
        uint[] indices = new uint[n * n * 6];
        for (int z = 0; z <= n; z++) for (int x = 0; x <= n; x++)
        {
            int v = z * (n + 1) + x;
            positions[v * 3] = (x / (float)n - .5f) * size;
            positions[v * 3 + 2] = (z / (float)n - .5f) * size;
            normals[v * 3 + 1] = 1;
            uvs[v * 2] = x / (float)n; uvs[v * 2 + 1] = z / (float)n;
            if (x < n && z < n)
            {
                int start = (z * n + x) * 6; uint a = (uint)v, b = a + 1, c = a + (uint)n + 1, d = c + 1;
                indices[start] = a; indices[start + 1] = c; indices[start + 2] = b;
                indices[start + 3] = b; indices[start + 4] = c; indices[start + 5] = d;
            }
        }
        return new(positions, normals, uvs, indices, new(-half, -s.GerstnerAmplitude * 2, -half),
            new(half, s.GerstnerAmplitude * 2, half), "Water",
            [new(0, indices.Length, new(s.DeepColor.X, s.DeepColor.Y, s.DeepColor.Z, Math.Clamp(s.Alpha, 0, 1)), Vector3.One, Vector4.Zero, 0, true, false, false, false, null, "Water")]);
    }
}
