using System.Numerics;
using Zhengyan.DigitalWife.GamePlayer.Runtime;
using Zhengyan.DigitalWife.GamePlayer.Web.Runtime;
using Zhengyan.DigitalWife.GameProjects;

internal static class ParticleParityTests
{
    public static void Run()
    {
        ParticleLifecycle();
        WaterContactAndRippleLifetime();
        Console.WriteLine("PASS Web particle lifetime, pause, emitter translation, water contact, respawn, ripple merge and expiry");
    }

    private static void ParticleLifecycle()
    {
        using RuntimeScene scene = new("particles", new(), path => path);
        RuntimeEntity emitter = AddEmitter(scene, "emitter", new(3, 4, 0), new(2, 0, 0));
        emitter.RotationDegrees = new(0, 90, 0);
        emitter.Scale = new(2, 2, 2);
        emitter.Definition.Particle.Acceleration = new(0, -4, 0);
        emitter.Definition.Particle.MinLifetime = emitter.Definition.Particle.MaxLifetime = 1.25f;
        WebSceneSimulation simulation = new();

        simulation.Update(scene, .5f);
        WebParticleVertex particle = simulation.GetParticles(scene, _ => "").Single().Vertices.Single();
        Check(particle.Position.SequenceEqual(new[] { 4f, 3f, 0f }), "Particle movement differs from the PC update order or emitter transform.");

        emitter.IsPlaying = false;
        emitter.Translate(0, 3, 0);
        simulation.Update(scene, 1);
        Check(simulation.GetParticles(scene, _ => "").Count == 0, "A paused emitter still draws particles.");
        emitter.IsPlaying = true;
        simulation.Update(scene, 0);
        particle = simulation.GetParticles(scene, _ => "").Single().Vertices.Single();
        Check(particle.Position.SequenceEqual(new[] { 4f, 6f, 0f }), "Paused particles did not retain their age and follow the emitter's translation.");

        simulation.Update(scene, .75f);
        particle = simulation.GetParticles(scene, _ => "").Single().Vertices.Single();
        Check(particle.Position.SequenceEqual(new[] { 3f, 7f, 0f }), "A particle did not respawn at age zero when its lifetime ended.");
    }

    private static void WaterContactAndRippleLifetime()
    {
        using RuntimeScene scene = new("rain", new(), path => path);
        RuntimeEntity water = scene.AddEntity(new GameEntity
        {
            Id = "water",
            Type = "water_surface",
            Water = new()
            {
                Size = 10, EnableInteraction = true, GerstnerWavesEnabled = false, InteractionRadius = .8f,
                RippleLifetimeSeconds = 10, ParticleRippleMinIntervalSeconds = 1.75f, ParticleRippleMergeDistance = .6f
            }
        });
        RuntimeEntity rain = AddEmitter(scene, "rain", new(0, .75f, 0), -2 * Vector3.UnitY, interacts: true);
        AddEmitter(scene, "edge", new(6, .75f, 0), -2 * Vector3.UnitY, interacts: true);
        AddEmitter(scene, "underwater", new(0, -4, 0), Vector3.Zero, interacts: true);
        AddEmitter(scene, "mist", new(0, .25f, 0), Vector3.Zero);
        WebSceneSimulation simulation = new();

        simulation.Update(scene, .25f);
        var batches = simulation.GetParticles(scene, _ => "").ToDictionary(p => p.Id);
        Check(batches["rain"].Vertices.Count == 0 && batches["edge"].Vertices.Count == 0,
            "A drop did not die when its radius reached the water.");
        Check(batches["underwater"].Vertices.Count == 1 && batches["mist"].Vertices.Count == 1,
            "The surface killed a deep spawn or a particle with interaction disabled.");
        Check(simulation.GetRipples(water.Id).Single().Center.SequenceEqual(new[] { 0f, 0f, 0f }),
            "A ripple was not projected to the water, or appeared outside the PC ripple footprint.");

        simulation.Update(scene, .25f);
        Check(simulation.GetParticles(scene, _ => "").Single(p => p.Id == "rain").Vertices.Single().Position[1] == .75f,
            "A killed raindrop did not respawn at the emitter on the next update.");
        Check(simulation.GetRipples(water.Id).Single().Age == .25f, "The same raindrop bypassed its ripple throttle.");
        rain.EnableWaterInteraction = false;

        RuntimeEntity nearby = AddEmitter(scene, "nearby", new(.25f, .25f, 0), Vector3.Zero, interacts: true);
        simulation.Update(scene, 2);
        WebRipple merged = simulation.GetRipples(water.Id).Single();
        Check(merged.Age == 0 && merged.Center[0] == .125f, "A nearby contact did not renew and merge with the older ripple.");
        nearby.EnableWaterInteraction = false;
        simulation.Update(scene, 9.75f);
        Check(simulation.GetRipples(water.Id).Single().Age == 9.75f, "The ripple expired before the configured ten seconds.");
        simulation.Update(scene, .5f);
        Check(simulation.GetRipples(water.Id).Count == 0, "The ripple survived past its configured lifetime.");
    }

    private static RuntimeEntity AddEmitter(RuntimeScene scene, string id, Vector3 position, Vector3 velocity, bool interacts = false)
        => scene.AddEntity(new GameEntity
        {
            Id = id,
            Type = "particle_system",
            Transform = new() { Position = Vector3Dto.FromVector3(position) },
            Particle = new()
            {
                ParticleCount = 1, SpawnBoxHalfExtents = Vector3Dto.Zero, VelocityJitter = Vector3Dto.Zero,
                BaseVelocity = Vector3Dto.FromVector3(velocity), Acceleration = Vector3Dto.Zero, RandomizeInitialAge = false,
                MinSize = .5f, MaxSize = .5f, MinLifetime = 2, MaxLifetime = 2,
                EnableWaterInteraction = interacts, KillOnWaterContact = true
            }
        });

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
