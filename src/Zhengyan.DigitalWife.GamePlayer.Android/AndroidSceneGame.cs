using System.Numerics;
using System.Diagnostics;
using Silk.NET.Maths;
using Zhengyan.DigitalWife.GamePlayer.Runtime;
using Zhengyan.DigitalWife.GameProjects;
using Zhengyan.DigitalWife.Mmd.Game;
using Zhengyan.DigitalWife.Mmd.Game.Components;
using Zhengyan.DigitalWife.Mmd.Game.Graphics;
using Zhengyan.DigitalWife.Mmd.Game.Pmx;
using Zhengyan.DigitalWife.Mmd.Game.Pmx.TransformUpdater;
using MotionLayerInfo = Zhengyan.DigitalWife.Mmd.Game.Pmx.MotionLayerInfo;

namespace Zhengyan.DigitalWife.GamePlayer.Android;

internal sealed class AndroidSceneGame : Game, IRuntimeTextureProvider
{
    internal readonly record struct DrawProfile(
        long DirectionalShadowTicks,
        long LocalShadowTicks,
        long ReflectionTicks,
        long RenderTextureTicks,
        long UnderwaterTicks)
    {
        public long AccountedTicks => DirectionalShadowTicks
            + LocalShadowTicks
            + ReflectionTicks
            + RenderTextureTicks
            + UnderwaterTicks;
    }

    private sealed class RenderTextureState
    {
        public required IRenderTarget Target { get; init; }
        public OrbitCamera Camera { get; } = new();
        public double LastRenderedSeconds { get; set; } = double.NegativeInfinity;
        public bool RefreshRequested { get; set; }
    }

    private readonly RuntimeScene _scene;
    private readonly string _projectDirectory;
    private readonly GameWindowSettings _windowSettings;
    private readonly AndroidQualitySettings _quality;
    private readonly AndroidRenderPolicy _renderPolicy;
    private readonly OrbitCamera _camera = new();
    private readonly Dictionary<string, PmxModelComponent> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ParticleSystemComponent> _particles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WaterSurfaceComponent> _waters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TexturedPlaneComponent> _planes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, OrbitCamera> _screenCameras = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RelationTransformUpdater> _relationUpdaters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _waterRippleTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<AndroidRuntimeEvent> _runtimeEvents = new();
    private PmxModelComponent[] _modelSnapshot = [];
    private ParticleSystemComponent[] _particleSnapshot = [];
    private WaterSurfaceComponent[] _waterSnapshot = [];
    private TexturedPlaneComponent[] _planeSnapshot = [];
    private long _loadedEntityRevision = -1;
    private readonly List<PointLightData> _pointLights = [];
    private readonly List<SpotLightData> _spotLights = [];
    private ShadowMapRenderer? _shadowRenderer;
    private Zhengyan.DigitalWife.Scripting.RuntimeGraphicsSnapshot _frameGraphics;
    private LocalLightShadowRenderer? _localLightShadowRenderer;
    private PlanarReflectionRenderer? _planarReflectionRenderer;
    private IUnderwaterPostProcessRenderer? _underwaterPostProcessRenderer;
    private SkyboxComponent? _skybox;
    private AndroidSpriteComponent? _spriteComponent;
    private AndroidRuntimeDebugDrawComponent? _debugDrawComponent;
    private readonly Dictionary<string, RenderTextureState> _renderTextures = new(StringComparer.OrdinalIgnoreCase);
    private bool _renderingRenderTexture;
    private string? _activeRenderTextureName;
    private long _reflectionTicks;
    private long _underwaterTicks;
    private readonly AndroidSceneLoading _loadingSequence = new();
    private LoadingScreenComponent? _loadingScreen;
    private readonly HashSet<GameComponent> _pausedLoadingComponents = [];
    internal DrawProfile LastDrawProfile { get; private set; }

    public bool IsReady => _loadingSequence.IsReady;
    public bool HasDrawnFrame { get; private set; }
    public Exception? LoadingError => _loadingSequence.Error;

    public float LoadingProgress => _loadingSequence.Progress;

    public string LoadingMessage => _loadingSequence.Message;

    public AndroidSceneGame(
        GameProject project,
        RuntimeScene scene,
        string projectDirectory,
        IRenderer renderer,
        Vector2D<int> backBufferSize)
        : base(CreateOptions(project, backBufferSize, renderer.Backend), renderer, backBufferSize)
    {
        _scene = scene ?? throw new ArgumentNullException(nameof(scene));
        _projectDirectory = projectDirectory ?? throw new ArgumentNullException(nameof(projectDirectory));
        _windowSettings = project.Window;
        scene.Runtime.Configure(project.Runtime,projectDirectory,()=>_models.Values.FirstOrDefault()?.ComputeBackend??"CPU",()=>
        {
            Options.UseVulkanCompute=project.Runtime.UseVulkanCompute;
            foreach(var model in _models.Values)model.ReloadForCurrentComputeSetting();
        },vulkanSupported:renderer.Backend==GraphicsBackend.Vulkan);
        scene.Window.Command += OnWindowCommand;
        _quality = project.AndroidQuality;
        _renderPolicy = AndroidRenderPolicy.Resolve(_quality, project.Window.AntiAliasingSamples);
        GraphicsQuality = scene.Graphics;
        _frameGraphics = GraphicsQuality.Capture();
        GraphicsQuality.ReportApplied(_frameGraphics.Revision, renderer.AntiAliasingSamples, 0, 0);
    }

    protected override void Initialize()
    {
        SyncCamera();
        if (!_windowSettings.DesktopSpriteMode) _loadingScreen = AddComponent(new LoadingScreenComponent(
            () => LoadingProgress, () => LoadingMessage,
            () => _scene.Definition.LoadingScreen, ResolvePath) { DrawOrder = int.MaxValue });
        foreach (RuntimeEntity entity in _scene.Entities)
        {
            RuntimeEntity captured = entity;
            EnqueueLoadingStep($"Loading entity: {captured.Name}", () =>
            {
                if (captured.IsPmxModel) LoadPmx(captured);
                else if (captured.IsParticleSystem) LoadParticle(captured);
                else if (captured.IsWaterSurface) LoadWater(captured);
                else if (captured.IsTexturedPlane) LoadPlane(captured);
            });
        }
        EnqueueLoadingStep("Loading skybox", SyncSkybox);
        EnqueueLoadingStep("Loading sprites", () =>
            _spriteComponent = AddComponent(new AndroidSpriteComponent(
                _scene.Definition, _windowSettings, ResolvePath, this) { DrawOrder = 10000 }));
        EnqueueLoadingStep("Preparing scene rendering", () =>
        {
            BindPmxRelations();
            RefreshComponentSnapshots();
            _loadedEntityRevision = _scene.EntityRevision;
            _shadowRenderer = new ShadowMapRenderer(this) { Resolution = _renderPolicy.ShadowMapSize,
                FilterSamples = _frameGraphics.ShadowsEnabled ? _frameGraphics.FilterSamples : 0, FilterRadius = _frameGraphics.FilterRadius };
            _localLightShadowRenderer = new LocalLightShadowRenderer(this) { Resolution = _renderPolicy.LocalShadowMapSize * 4,
                FilterSamples = _frameGraphics.ShadowsEnabled ? _frameGraphics.FilterSamples : 0, FilterRadius = _frameGraphics.FilterRadius };
            _planarReflectionRenderer = new PlanarReflectionRenderer(this);
            _underwaterPostProcessRenderer = GraphicsDevice.Renderer.Services
                .CreateUnderwaterPostProcessRenderer("AndroidUnderwater");
            _debugDrawComponent = AddComponent(new AndroidRuntimeDebugDrawComponent(this) { DrawOrder = 9000 });
            SyncSceneComponents();
        });
    }

    public void CompleteInitialization()
    {
        while (!IsReady && LoadingError is null) ProcessLoadingStep();
        if (LoadingError is not null) throw new InvalidOperationException(LoadingMessage, LoadingError);
    }

    protected override void PrepareRenderFrame()
    {
        _frameGraphics = GraphicsQuality.Capture();
        string profile = (_quality.Profile ?? "auto").Trim().ToLowerInvariant();
        if (_frameGraphics.OverrideSceneSamples)
            GraphicsDevice.Renderer.SetAntiAliasingSamples(Math.Min(_frameGraphics.SceneSamples, profile == "low" ? 1 : profile == "medium" ? 2 : 16));
        if (_shadowRenderer is not null && _localLightShadowRenderer is not null)
        {
            _shadowRenderer.Resolution = _frameGraphics.ShadowsEnabled
                ? Math.Min(_frameGraphics.DirectionalResolution, profile == "low" ? 512 : profile == "medium" ? 1024 : 8192) : _renderPolicy.ShadowMapSize;
            _localLightShadowRenderer.Resolution = (_frameGraphics.ShadowsEnabled
                ? Math.Min(_frameGraphics.LocalLightResolution, profile == "low" ? 256 : profile == "medium" ? 512 : 2048) : _renderPolicy.LocalShadowMapSize) * 4;
            _shadowRenderer.FilterSamples = _localLightShadowRenderer.FilterSamples = _frameGraphics.ShadowsEnabled ? _frameGraphics.FilterSamples : 0;
            _shadowRenderer.FilterRadius = _localLightShadowRenderer.FilterRadius = _frameGraphics.FilterRadius;
        }
        GraphicsQuality.ReportApplied(_frameGraphics.Revision, GraphicsDevice.AntiAliasingSamples,
            GraphicsQuality.Shadows.ActualDirectionalResolution, GraphicsQuality.Shadows.ActualLocalLightResolution);
    }

    protected override void Update(GameTime gameTime)
    {
        if (!IsReady)
        {
            ProcessLoadingStep();
            return;
        }
        SyncCamera();
        SyncSceneComponents();
    }

    protected override void LateUpdate(GameTime gameTime)
    {
        if (IsReady) UpdateWaterInteractions(gameTime.TotalSeconds);
    }

    internal void EnqueueLoadingStep(string message, Action action) => _loadingSequence.Enqueue(message, () =>
    {
        // Emit before native work: a Mono/driver abort cannot be caught by the
        // loading error handler, but logcat will still identify the active step.
        global::Android.Util.Log.Info("ZhengyanGamePlayer", $"Loading step begin: {message}");
        long start = Stopwatch.GetTimestamp();
        action();
        global::Android.Util.Log.Info("ZhengyanGamePlayer",
            $"Loading step complete ({Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms): {message}");
    });

    private void ProcessLoadingStep()
    {
        _loadingSequence.Advance();
        if (_loadingScreen is not null) _loadingScreen.Visible = !IsReady;
        if (IsReady)
        {
            foreach (GameComponent component in _pausedLoadingComponents) component.Enabled = true;
            _pausedLoadingComponents.Clear();
        }
        else
        {
            foreach (GameComponent component in Components)
            {
                if (!component.Enabled || ReferenceEquals(component, _loadingScreen)) continue;
                _pausedLoadingComponents.Add(component);
                component.Enabled = false;
            }
        }
    }

    public IReadOnlyList<AndroidRuntimeEvent> DrainRuntimeEvents()
    {
        AndroidRuntimeEvent[] events = _runtimeEvents.ToArray();
        _runtimeEvents.Clear();
        return events;
    }

    private void UpdateWaterInteractions(double now)
    {
        if (_waters.Count == 0)
            return;

        foreach ((string waterId, WaterSurfaceComponent water) in _waters)
        {
            RuntimeEntity? waterEntity = _scene.GetEntity(waterId);
            if (waterEntity is null || !waterEntity.Definition.Water.EnableInteraction)
                continue;

            float radius = Math.Max(waterEntity.Definition.Water.InteractionRadius, 0.05f);
            float strength = Math.Max(waterEntity.Definition.Water.InteractionStrength, 0.0f);
            float halfSize = Math.Max(waterEntity.Definition.Water.Size, 0.1f)
                * MathF.Max(MathF.Abs(waterEntity.Definition.Transform.Scale.X), MathF.Abs(waterEntity.Definition.Transform.Scale.Z));

            foreach (RuntimeEntity entity in _scene.Entities)
            {
                if (string.Equals(entity.Id, waterEntity.Id, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(entity.Type, "particle_system", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (RuntimeCollider collider in RuntimePhysics.CreateColliders(entity))
                {
                    if (collider.Shape == "mesh")
                        continue;
                    Vector3 center = collider.Shape == "box" ? collider.Box.Center : collider.Capsule.Center;
                    float colliderRadius = collider.Shape == "box"
                        ? collider.Box.HalfExtents.Length()
                        : collider.Capsule.Radius + Vector3.Distance(collider.Capsule.Start, collider.Capsule.End) * 0.5f;
                    if (!water.TryGetSurfaceHeight(center, out float surfaceY)
                        || MathF.Abs(center.Y - surfaceY) > colliderRadius)
                        continue;
                    Vector3 local = center - waterEntity.Position;
                    if (MathF.Abs(local.X) > halfSize || MathF.Abs(local.Z) > halfSize)
                        continue;
                    string key = $"{waterEntity.Id}:{entity.Id}:{collider.Id}";
                    if (!_waterRippleTimes.TryGetValue(key, out double last) || now - last >= 0.35)
                    {
                        _waterRippleTimes[key] = now;
                        water.AddRipple(new Vector3(center.X, surfaceY, center.Z), radius, strength);
                    }
                }
            }

            foreach ((string particleId, ParticleSystemComponent particles) in _particles)
            {
                RuntimeEntity? particleEntity = _scene.GetEntity(particleId);
                if (particleEntity is null || !particleEntity.EnableWaterInteraction)
                    continue;

                WaterSurfaceSettings settings = waterEntity.Definition.Water;
                foreach (ParticleCollisionSample sample in particles.GetCollisionSamples())
                {
                    Vector3 local = sample.Position - waterEntity.Position;
                    if (MathF.Abs(local.X) > halfSize || MathF.Abs(local.Z) > halfSize
                        || !water.TryGetSurfaceHeight(sample.Position, out float surfaceY))
                        continue;

                    if (ParticleWaterRipplePolicy.IsRippleContact(sample, waterEntity.Position, settings.Size, settings.InteractionRadius))
                    {
                        string key = ParticleWaterRipplePolicy.BuildKey(waterEntity.Id, particleId, sample.Index);
                        double minInterval = Math.Max(0.0f, settings.ParticleRippleMinIntervalSeconds);
                        if (!_waterRippleTimes.TryGetValue(key, out double last) || now - last >= minInterval)
                        {
                            _waterRippleTimes[key] = now;
                            water.AddParticleRipple(new Vector3(sample.Position.X, surfaceY, sample.Position.Z),
                                settings.InteractionRadius, settings.InteractionStrength, settings.ParticleRippleMergeDistance);
                        }
                    }

                    if (particleEntity.KillOnWaterContact
                        && ParticleWaterRipplePolicy.IsSurfaceContact(sample, surfaceY, settings.InteractionRadius))
                        particles.KillParticle(sample.Index);
                }
            }
        }
    }

    protected override void Draw(GameTime gameTime)
    {
        HasDrawnFrame = true;
        LastDrawProfile = default;
        _reflectionTicks = 0;
        _underwaterTicks = 0;
        if (!IsReady || _shadowRenderer is null || _localLightShadowRenderer is null)
        {
            return;
        }

        LightingSettings lighting = _scene.Definition.Lighting;
        long phaseStart = Stopwatch.GetTimestamp();
        _shadowRenderer.Render(
            gameTime,
            _modelSnapshot,
            _particleSnapshot,
            _planeSnapshot,
            lighting.LightDirection.ToVector3(),
            lighting.ShadowColor.ToVector4(),
            Math.Max(GraphicsDevice.BackBufferSize.X, 1),
            Math.Max(GraphicsDevice.BackBufferSize.Y, 1),
            GraphicsDevice.RestoreBackBuffer);
        long directionalShadowEnd = Stopwatch.GetTimestamp();
        _localLightShadowRenderer.Render(
            gameTime,
            _modelSnapshot,
            _particleSnapshot,
            _pointLights,
            _spotLights,
            lighting.ShadowColor.W,
            GraphicsDevice.RestoreBackBuffer);
        long localShadowEnd = Stopwatch.GetTimestamp();
        ShadowMapBinding? binding = _shadowRenderer.CurrentBinding;
        GraphicsQuality.ReportApplied(_frameGraphics.Revision, GraphicsDevice.AntiAliasingSamples,
            binding is { } directional ? (int)MathF.Round(1 / directional.TexelSize.X) : 0,
            _localLightShadowRenderer.CurrentBinding is { } local ? (int)MathF.Round(1 / local.TexelSize.X) / 4 : 0);
        foreach (PmxModelComponent model in _models.Values)
        {
            model.ShadowMap = binding;
            model.LocalLightShadowMap = _localLightShadowRenderer.CurrentBinding;
        }
        foreach (TexturedPlaneComponent plane in _planes.Values) plane.ShadowMap = binding;

        // Offscreen textures use their configured pixel dimensions on every
        // platform. Apply the phone's display scale only to screen cameras.
        foreach (PmxModelComponent model in _modelSnapshot) model.EdgeWidthScale = 1.0f;
        RenderSceneTextures(gameTime);
        long renderTextureEnd = Stopwatch.GetTimestamp();

        // Every output uses the same component passes on both Android backends.
        int width = Math.Max(GraphicsDevice.BackBufferSize.X, 1);
        int height = Math.Max(GraphicsDevice.BackBufferSize.Y, 1);
        float edgeWidthScale = AndroidRenderPolicy.ResolvePmxEdgeWidthScale(
            width, height, _windowSettings.Width, _windowSettings.Height);
        foreach (PmxModelComponent model in _modelSnapshot) model.EdgeWidthScale = edgeWidthScale;
        foreach (RuntimeCamera runtimeCamera in _scene.RenderCameras)
        {
            RuntimeViewport viewport = ResolveViewport(runtimeCamera, width, height);
            OrbitCamera camera = ResolveScreenCamera(runtimeCamera, viewport.Width, viewport.Height);
            if (TryDrawUnderwaterCamera(
                gameTime,
                camera,
                viewport,
                ScreenClearColor(lighting)))
            {
                continue;
            }

            Action restoreViewport = () => RestoreBackBufferViewport(viewport);
            RenderPlanarReflections(gameTime, camera, viewport.Width, viewport.Height, restoreViewport);
            restoreViewport();
            GraphicsDevice.ClearViewport(
                viewport.X,
                viewport.Y,
                viewport.Width,
                viewport.Height,
                ScreenClearColor(lighting));
            ApplyCameraToComponents(camera);
            DrawSkyboxOnly(gameTime);
            _spriteComponent?.DrawBackground(
                gameTime,
                viewport.Width,
                viewport.Height,
                0,
                0,
                viewport.Width,
                viewport.Height);
            DrawSceneComponentsWithCamera(gameTime, camera, includeSkybox: false);
            _debugDrawComponent?.Draw(gameTime, camera);
        }
        GraphicsDevice.SetScissor(0, 0, width, height, enabled: false);
        GraphicsDevice.SetViewport(0, 0, width, height);
        ApplyCameraToComponents(_camera);
        _spriteComponent?.Draw(gameTime);

        LastDrawProfile = new DrawProfile(
            directionalShadowEnd - phaseStart,
            localShadowEnd - directionalShadowEnd,
            _reflectionTicks,
            renderTextureEnd - localShadowEnd,
            _underwaterTicks);

    }


    protected override void UnloadContent()
    {
        _scene.Window.Command -= OnWindowCommand;
        _shadowRenderer?.Dispose();
        _shadowRenderer = null;
        _localLightShadowRenderer?.Dispose();
        _localLightShadowRenderer = null;
        _planarReflectionRenderer?.Dispose();
        _planarReflectionRenderer = null;
        _underwaterPostProcessRenderer?.Dispose();
        _underwaterPostProcessRenderer = null;
        foreach (RenderTextureState state in _renderTextures.Values)
        {
            state.Target.Dispose();
        }
        _renderTextures.Clear();
    }

    public bool TrySetMotionLayerState(
        string entityIdOrName,
        int layerIndex,
        float? frame,
        bool? playing,
        bool? loop,
        float? playbackSpeed,
        float? weight)
    {
        PmxModelComponent? model = FindModel(entityIdOrName);
        if (model is null || (uint)layerIndex >= (uint)model.MotionLayerCount)
        {
            return false;
        }

        MotionLayerInfo layer = model.GetMotionLayers()[layerIndex];
        if (frame.HasValue) model.TrySetMotionLayerFrame(layer.MotionPath, frame.Value);
        if (playing.HasValue) model.TrySetMotionLayerPlaying(layer.MotionPath, playing.Value);
        if (weight.HasValue) model.TrySetMotionLayerWeight(layer.MotionPath, weight.Value);
        if (loop.HasValue) model.LoopMotion = loop.Value;
        if (playbackSpeed.HasValue) model.PlaybackSpeed = Math.Max(playbackSpeed.Value, 0.0f);
        return true;
    }

    public bool TrySetMotionState(string entityIdOrName, float? frame, bool? playing)
    {
        PmxModelComponent? model = FindModel(entityIdOrName);
        if (model is null)
        {
            return false;
        }

        foreach (MotionLayerInfo layer in model.GetMotionLayers())
        {
            if (frame.HasValue) model.TrySetMotionLayerFrame(layer.MotionPath, frame.Value);
            if (playing.HasValue) model.TrySetMotionLayerPlaying(layer.MotionPath, playing.Value);
        }
        return true;
    }

    public bool TryResetPhysics(string entityIdOrName)
    {
        PmxModelComponent? model = FindModel(entityIdOrName);
        if (model is null)
        {
            return false;
        }

        model.ResetPhysics();
        return true;
    }

    public void ApplyMotion(RuntimeEntity entity, string motionPath)
    {
        PmxModelComponent? model = FindModel(entity.Id);
        if (model is null)
        {
            return;
        }

        model.SetMotionLayers(
        [
            new MotionLayerDefinition(GameProjectPath.ToAbsolute(_projectDirectory, motionPath), 1.0f)
        ]);
        model.IsPlaying = true;
    }

    private void SyncSkybox()
    {
        SkyboxSettings skybox = _scene.Definition.Skybox;
        if (skybox.Enabled && !_windowSettings.DesktopSpriteMode)
        {
            string path = ResolvePath(skybox.TexturePath);
            if (_skybox is null && File.Exists(path))
            {
                _skybox = AddComponent(new SkyboxComponent(_camera, path)
                {
                    Exposure = skybox.Exposure,
                    Tint = skybox.Tint.ToVector3(),
                    DrawOrder = -10000
                });
            }
            if (_skybox is not null)
            {
                _skybox.TexturePath = path;
                _skybox.Visible = true;
                _skybox.Exposure = skybox.Exposure;
                _skybox.Tint = skybox.Tint.ToVector3();
            }
        }
        else if (_skybox is not null) _skybox.Visible = false;
    }

    private void LoadPmx(RuntimeEntity entity)
    {
        string path = ResolvePath(entity.Definition.AssetPath);
        if (!File.Exists(path))
        {
            return;
        }

        PmxModelComponent model = AddComponent(new PmxModelComponent(path)
        {
            Camera = _camera,
            RuntimeTextureProvider = this,
            DrawOrder = 100
        });
        ApplyEntity(entity, model, includeMotions: true);
        _models[entity.Id] = model;
        entity.ScriptAssetPathResolver=ResolvePath;
        entity.PmxScriptApi=new AndroidPmxScriptApi(()=>model,entity);
    }

    private void LoadParticle(RuntimeEntity entity)
    {
        ParticleSystemSettings settings = ToParticleSettings(entity.Definition.Particle);
        settings.ParticleCount = Math.Min(settings.ParticleCount, _renderPolicy.ParticleCount);
        if (!string.IsNullOrWhiteSpace(settings.TexturePath)) settings.TexturePath = ResolvePath(settings.TexturePath);
        ParticleSystemComponent component = AddComponent(new ParticleSystemComponent(_camera, settings)
        {
            DrawOrder = 130
        });
        component.RuntimeTextureProvider = this;
        ApplyEntity(entity, component, resetParticles: false);
        _particles[entity.Id] = component;
    }

    private void LoadWater(RuntimeEntity entity)
    {
        WaterSurfaceSettings settings = entity.Definition.Water;
        WaterSurfaceComponent component = AddComponent(new WaterSurfaceComponent(
            _camera,
            Math.Max(settings.Size, 0.1f),
            meshResolution: Math.Clamp(settings.GerstnerMeshResolution, 8, 256))
        {
            DrawOrder = 120
        });
        ApplyEntity(entity, component);
        _waters[entity.Id] = component;
    }

    private void LoadPlane(RuntimeEntity entity)
    {
        TexturedPlaneComponent component = AddComponent(new TexturedPlaneComponent(_camera, ResolvePlaneTexture(entity))
        {
            DrawOrder = 115
        });
        component.RuntimeTextureProvider = this;
        ApplyEntity(entity, component);
        _planes[entity.Id] = component;
        entity.ScriptAssetPathResolver=ResolvePath;
        entity.PmxScriptApi=new AndroidPmxScriptApi(()=>component,entity);
    }

    private void SyncSceneComponents()
    {
        SyncSkybox();
        if (_loadedEntityRevision != _scene.EntityRevision)
        {
            ReconcileSceneComponents();
            BindPmxRelations();
            RefreshComponentSnapshots();
            _loadedEntityRevision = _scene.EntityRevision;
        }

        foreach (RuntimeEntity entity in _scene.Entities)
        {
            if (_models.TryGetValue(entity.Id, out PmxModelComponent? model)) ApplyEntity(entity, model, includeMotions: false);
            if (_particles.TryGetValue(entity.Id, out ParticleSystemComponent? particle)) ApplyEntity(entity, particle, resetParticles: false);
            if (_waters.TryGetValue(entity.Id, out WaterSurfaceComponent? water)) ApplyEntity(entity, water);
            if (_planes.TryGetValue(entity.Id, out TexturedPlaneComponent? plane)) ApplyEntity(entity, plane);
        }

        RefreshLights();
        LightingSettings lighting = _scene.Definition.Lighting;
        GraphicsDevice.ClearColor = ScreenClearColor(lighting);
        foreach (PmxModelComponent model in _models.Values)
        {
            model.LightColor = lighting.LightColor.ToVector3();
            model.LightDirection = lighting.LightDirection.ToVector3();
            model.AmbientLightColor = lighting.AmbientColor.ToVector3();
            model.AmbientLightStrength = lighting.AmbientStrength;
            model.ShadowColor = lighting.ShadowColor.ToVector4();
            model.PointLights = _pointLights;
            model.SpotLights = _spotLights;
        }
    }

    private void BindPmxRelations()
    {
        foreach ((string targetId, RelationTransformUpdater updater) in _relationUpdaters)
            if (_models.TryGetValue(targetId, out PmxModelComponent? target)) target.RemoveTransformUpdater(updater);
        _relationUpdaters.Clear();

        foreach (RuntimeEntity entity in _scene.PmxModels)
        {
            if (!entity.Definition.Relation.Enabled || string.IsNullOrWhiteSpace(entity.Definition.Relation.RelationEntity)
                || !_models.TryGetValue(entity.Id, out PmxModelComponent? target)
                || !_models.TryGetValue(entity.Definition.Relation.RelationEntity, out PmxModelComponent? relation)
                || ReferenceEquals(target, relation))
            {
                continue;
            }

            RelationTransformUpdater updater = target.CreateRelationTransformUpdater(
                relation, entity.Definition.Relation.BindComponentTransform);
            updater.BindLighting = entity.Definition.Relation.BindLighting;
            _relationUpdaters[entity.Id] = updater;
        }
    }

    private void RefreshComponentSnapshots()
    {
        _modelSnapshot = _models.Values.ToArray();
        _particleSnapshot = _particles.Values.ToArray();
        _waterSnapshot = _waters.Values.ToArray();
        _planeSnapshot = _planes.Values.ToArray();
    }

    private void ReconcileSceneComponents()
    {
        RuntimeEntity[] entities = _scene.Entities.ToArray();
        HashSet<string> pmxIds = entities.Where(entity => entity.IsPmxModel)
            .Select(entity => entity.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> particleIds = entities.Where(entity => entity.IsParticleSystem)
            .Select(entity => entity.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> waterIds = entities.Where(entity => entity.IsWaterSurface)
            .Select(entity => entity.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> planeIds = entities.Where(entity => entity.IsTexturedPlane)
            .Select(entity => entity.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        RemoveStaleComponents(_models, pmxIds);
        RemoveStaleComponents(_particles, particleIds);
        RemoveStaleComponents(_waters, waterIds);
        RemoveStaleComponents(_planes, planeIds);

        foreach (RuntimeEntity entity in entities)
        {
            if (entity.IsPmxModel && !_models.ContainsKey(entity.Id)) LoadPmx(entity);
            else if (entity.IsParticleSystem && !_particles.ContainsKey(entity.Id)) LoadParticle(entity);
            else if (entity.IsWaterSurface && !_waters.ContainsKey(entity.Id)) LoadWater(entity);
            else if (entity.IsTexturedPlane && !_planes.ContainsKey(entity.Id)) LoadPlane(entity);
        }

        if (_spriteComponent is null && _scene.Definition.Sprites.Count != 0)
        {
            _spriteComponent = AddComponent(new AndroidSpriteComponent(
                _scene.Definition,
                _windowSettings,
                ResolvePath)
            {
                DrawOrder = 10000
            });
        }
    }

    private void RemoveStaleComponents<T>(Dictionary<string, T> components, HashSet<string> validIds)
        where T : DrawableGameComponent
    {
        foreach (string staleId in components.Keys.Where(id => !validIds.Contains(id)).ToArray())
        {
            T component = components[staleId];
            components.Remove(staleId);
            RemoveComponent(component);
        }
    }

    private void SyncCamera()
    {
        RuntimeCamera camera = _scene.MainCamera;
        _camera.Width = Math.Max(GraphicsDevice.BackBufferSize.X, 1);
        _camera.Height = Math.Max(GraphicsDevice.BackBufferSize.Y, 1);
        ApplyCameraSettings(_camera, camera.Settings, _camera.Width, _camera.Height);
    }

    public bool RequestRenderTextureRefresh(string idOrName)
    {
        RenderTextureSettings? settings = FindRenderTextureSettings(idOrName);
        if (settings is null) return false;
        RenderTextureState state = GetOrCreateRenderTexture(settings.Name);
        state.RefreshRequested = true;
        return true;
    }

    public bool ConfigureRenderTexture(string idOrName, string refreshMode, float intervalSeconds)
    {
        RenderTextureSettings? settings = FindRenderTextureSettings(idOrName);
        if (settings is null) return false;
        string normalized = NormalizeRefreshMode(refreshMode);
        settings.RefreshMode = normalized;
        settings.RefreshIntervalSeconds = Math.Max(intervalSeconds, 0.01f);
        RenderTextureState state = GetOrCreateRenderTexture(settings.Name);
        state.RefreshRequested = true;
        return true;
    }

    public AndroidRenderTextureInfo? GetRenderTexture(string idOrName)
    {
        RenderTextureSettings? settings = FindRenderTextureSettings(idOrName);
        if (settings is null || string.IsNullOrWhiteSpace(settings.Name)) return null;
        if (!_renderTextures.TryGetValue(settings.Name, out RenderTextureState? state)) return null;
        return ToRenderTextureInfo(settings, state);
    }

    public IReadOnlyList<AndroidRenderTextureInfo> GetRenderTextures()
    {
        List<AndroidRenderTextureInfo> result = [];
        foreach (RenderTextureSettings settings in _scene.Definition.RenderTextures.Where(item => item.Enabled && !string.IsNullOrWhiteSpace(item.Name)))
        {
            if (_renderTextures.TryGetValue(settings.Name, out RenderTextureState? state))
            {
                result.Add(ToRenderTextureInfo(settings, state));
            }
        }
        return result;
    }

    public bool TryGetTexture(string textureReference, out uint textureId)
    {
        string name = NormalizeRenderTextureName(textureReference);
        if (!string.IsNullOrWhiteSpace(name)
            && !string.Equals(name, _activeRenderTextureName, StringComparison.OrdinalIgnoreCase)
            && FindRenderTextureSettings(name)?.Enabled == true
            && _renderTextures.TryGetValue(name, out RenderTextureState? state)
            && state.Target.LegacyColorTextureId != 0)
        {
            textureId = state.Target.LegacyColorTextureId;
            return true;
        }

        textureId = 0;
        return false;
    }

    public bool TryGetTextureHandle(string textureReference, out RuntimeTextureHandle handle)
    {
        string name = NormalizeRenderTextureName(textureReference);
        if (!string.IsNullOrWhiteSpace(name)
            && !string.Equals(name, _activeRenderTextureName, StringComparison.OrdinalIgnoreCase)
            && FindRenderTextureSettings(name)?.Enabled == true
            && _renderTextures.TryGetValue(name, out RenderTextureState? state)
            && (state.Target.LegacyColorTextureId != 0 || state.Target.NativeColorResource is not null))
        {
            handle = new RuntimeTextureHandle(
                state.Target.Backend,
                state.Target.LegacyColorTextureId,
                state.Target.NativeColorResource);
            return handle.IsValid;
        }

        handle = default;
        return false;
    }

    private void RenderSceneTextures(GameTime gameTime)
    {
        if (_renderingRenderTexture)
        {
            return;
        }

        _renderingRenderTexture = true;
        try
        {
            HashSet<string> validNames = new(StringComparer.OrdinalIgnoreCase);
            foreach (RenderTextureSettings settings in _scene.Definition.RenderTextures.Where(item => item.Enabled))
            {
                if (string.IsNullOrWhiteSpace(settings.Name)) continue;
                validNames.Add(settings.Name);
                RenderTextureState state = GetOrCreateRenderTexture(settings.Name);
                state.Target.EnsureSize(Math.Max(settings.Width, 1), Math.Max(settings.Height, 1),
                    _frameGraphics.OverrideSceneSamples ? GraphicsDevice.AntiAliasingSamples : 1);
                if (!ShouldRenderRenderTexture(settings, state, gameTime.TotalSeconds)) continue;

                RuntimeCamera camera = _scene.GetCamera(settings.Camera) ?? _scene.MainCamera;
                state.Camera.Width = state.Target.Width;
                state.Camera.Height = state.Target.Height;
                ApplyCameraSettings(state.Camera, camera.Settings, state.Target.Width, state.Target.Height);
                _activeRenderTextureName = settings.Name;
                state.Target.BeginPass(settings.ClearColor.ToVector4());
                try
                {
                    RenderPlanarReflections(
                        gameTime,
                        state.Camera,
                        state.Target.Width,
                        state.Target.Height,
                        state.Target.ResumePass);
                    DrawSceneComponentsWithCamera(gameTime, state.Camera);
                    state.LastRenderedSeconds = gameTime.TotalSeconds;
                    state.RefreshRequested = false;
                }
                finally
                {
                    state.Target.EndPass();
                    _activeRenderTextureName = null;
                    GraphicsDevice.RestoreBackBuffer();
                }
            }

            foreach (string staleName in _renderTextures.Keys.Where(name => !validNames.Contains(name)).ToArray())
            {
                _renderTextures[staleName].Target.Dispose();
                _renderTextures.Remove(staleName);
            }
        }
        finally
        {
            GraphicsDevice.RestoreBackBuffer();
            _activeRenderTextureName = null;
            _renderingRenderTexture = false;
        }
    }

    private RuntimeViewport ResolveViewport(RuntimeCamera runtimeCamera, int width, int height)
    {
        SceneCameraSettings definition = runtimeCamera.Definition;
        if (!definition.Viewport.Enabled)
            return new RuntimeViewport(0, 0, width, height);
        LayoutRect rect = LayoutResolver.Resolve(definition.Viewport.LayoutMode,
            definition.Viewport.X, definition.Viewport.Y,
            definition.Viewport.Width, definition.Viewport.Height,
            width, height, Math.Max(_windowSettings.Width, 1), Math.Max(_windowSettings.Height, 1));
        int x = Math.Clamp((int)MathF.Round(rect.X), 0, Math.Max(width - 1, 0));
        int y = Math.Clamp((int)MathF.Round(rect.Y), 0, Math.Max(height - 1, 0));
        int viewportWidth = Math.Clamp((int)MathF.Round(rect.Width), 1, Math.Max(width - x, 1));
        int viewportHeight = Math.Clamp((int)MathF.Round(rect.Height), 1, Math.Max(height - y, 1));
        return new RuntimeViewport(x,
            GraphicsDevice.ResolveFramebufferViewportY(y, viewportHeight, height),
            viewportWidth, viewportHeight);
    }

    private OrbitCamera ResolveScreenCamera(RuntimeCamera runtimeCamera, int width, int height)
    {
        if (!_screenCameras.TryGetValue(runtimeCamera.Id, out OrbitCamera? camera))
        {
            camera = new OrbitCamera();
            _screenCameras.Add(runtimeCamera.Id, camera);
        }
        ApplyCameraSettings(camera, runtimeCamera.Settings, width, height);
        return camera;
    }

    private void RestoreBackBufferViewport(RuntimeViewport viewport)
    {
        GraphicsDevice.RestoreBackBuffer();
        GraphicsDevice.SetViewport(viewport.X, viewport.Y, viewport.Width, viewport.Height);
        GraphicsDevice.SetScissor(viewport.X, viewport.Y, viewport.Width, viewport.Height, enabled: true);
    }

    private void RenderPlanarReflections(GameTime gameTime, OrbitCamera camera, int width, int height, Action restoreTarget)
    {
        if (_planarReflectionRenderer is null) return;
        long start = Stopwatch.GetTimestamp();
        DrawableGameComponent[] excluded = Components.OfType<DrawableGameComponent>()
            .Where(component => component is AndroidSpriteComponent or AndroidRuntimeDebugDrawComponent).ToArray();
        // Keep selection deterministic and clear bindings on surfaces outside
        // the budget so an old reflection cannot survive a quality change.
        WaterSurfaceComponent[] waters = _waterSnapshot.Where(water => water.Visible && water.MirrorReflectionEnabled && water.Alpha > 0.001f)
            .Take(_renderPolicy.ReflectionCount).ToArray();
        TexturedPlaneComponent[] planes = _planeSnapshot.Where(plane => plane.Visible && plane.MirrorReflectionEnabled && plane.MirrorReflectionStrength > 0.001f)
            .Take(Math.Max(_renderPolicy.ReflectionCount - waters.Length, 0)).ToArray();
        foreach (WaterSurfaceComponent water in _waterSnapshot) water.ClearPlanarReflection();
        foreach (TexturedPlaneComponent plane in _planeSnapshot) plane.ClearPlanarReflection();
        (width, height) = AndroidRenderPolicy.ResolveReflectionSize(width, height, _quality.Profile);
        int surfaces = Math.Max(waters.Length + planes.Length, 1);
        long budgetBytes = Math.Max(_quality.RenderTargetMemoryBudgetMb, 1) * 1024L * 1024;
        int cameraCount = Math.Max(_scene.RenderCameras.Count + _scene.Definition.RenderTextures.Count(item => item.Enabled), 1);
        int divisor = 1;
        while (divisor < 8 && (long)Math.Max(width / divisor, 1) * Math.Max(height / divisor, 1) * 8 * surfaces * cameraCount > budgetBytes / 2)
            divisor++;
        _planarReflectionRenderer.ResolutionDivisor = divisor;
        _planarReflectionRenderer.RenderAll(
            gameTime, camera, waters, planes, excluded,
            ApplyCameraToComponents, ApplyCameraToComponents, GraphicsDevice.ClearColor,
            width, height, restoreTarget);
        _reflectionTicks += Stopwatch.GetTimestamp() - start;
        foreach (var pair in _waters) _scene.GetEntity(pair.Key)?.ReportReflectionSamples(pair.Value.ActualReflectionSamples);
        foreach (var pair in _planes) _scene.GetEntity(pair.Key)?.ReportReflectionSamples(pair.Value.ActualReflectionSamples);
    }

    private void DrawSkyboxOnly(GameTime gameTime)
    {
        if (_skybox is not null && _skybox.Visible)
            _skybox.Draw(gameTime);
    }

    private void DrawSceneComponentsWithCamera(GameTime gameTime, OrbitCamera camera, bool includeSkybox = true)
    {
        OrbitCamera? previousSkybox = _skybox?.Camera;
        OrbitCamera?[] previousModels = _models.Values.Select(model => model.Camera).ToArray();
        OrbitCamera[] previousParticles = _particles.Values.Select(particle => particle.Camera).ToArray();
        OrbitCamera[] previousWaters = _waters.Values.Select(water => water.Camera).ToArray();
        OrbitCamera[] previousPlanes = _planes.Values.Select(plane => plane.Camera).ToArray();
        try
        {
            ApplyCameraToComponents(camera);

            List<DrawableGameComponent> drawables = [];
            if (includeSkybox && _skybox is not null) drawables.Add(_skybox);
            drawables.AddRange(_models.Values);
            drawables.AddRange(_planes.Values);
            drawables.AddRange(_waters.Values);
            drawables.AddRange(_particles.Values);
            foreach (DrawableGameComponent drawable in drawables.OrderBy(component => component.DrawOrder))
            {
                if (drawable.Visible) drawable.Draw(gameTime);
            }
        }
        finally
        {
            if (_skybox is not null && previousSkybox is not null) _skybox.Camera = previousSkybox;
            int modelIndex = 0;
            foreach (PmxModelComponent model in _models.Values) model.Camera = previousModels[modelIndex++];
            int particleIndex = 0;
            foreach (ParticleSystemComponent particle in _particles.Values) particle.Camera = previousParticles[particleIndex++];
            int waterIndex = 0;
            foreach (WaterSurfaceComponent water in _waters.Values) water.Camera = previousWaters[waterIndex++];
            int planeIndex = 0;
            foreach (TexturedPlaneComponent plane in _planes.Values) plane.Camera = previousPlanes[planeIndex++];
        }
    }

    private void ApplyCameraToComponents(OrbitCamera camera)
    {
        if (_skybox is not null) _skybox.Camera = camera;
        foreach (PmxModelComponent model in _models.Values) model.Camera = camera;
        foreach (ParticleSystemComponent particle in _particles.Values) particle.Camera = camera;
        foreach (WaterSurfaceComponent water in _waters.Values) water.Camera = camera;
        foreach (TexturedPlaneComponent plane in _planes.Values) plane.Camera = camera;
    }

    private bool TryDrawUnderwaterCamera(GameTime gameTime, OrbitCamera camera, RuntimeViewport viewport, Vector4 clearColor)
    {
        if (_windowSettings.DesktopSpriteMode || _underwaterPostProcessRenderer is null || !TryResolveUnderwaterSettings(camera, out UnderwaterPostProcessSettings settings))
        {
            return false;
        }

        long start = Stopwatch.GetTimestamp();
        int width = viewport.Width;
        int height = viewport.Height;
        _underwaterPostProcessRenderer.BeginCapture(width, height, clearColor, _frameGraphics.OverrideSceneSamples ? GraphicsDevice.AntiAliasingSamples : 1);
        try
        {
            RenderPlanarReflections(gameTime, camera, width, height, _underwaterPostProcessRenderer.ResumeCapture);
            ApplyCameraToComponents(camera);
            DrawSkyboxOnly(gameTime);
            _spriteComponent?.DrawBackground(gameTime, width, height, 0, 0, width, height);
            DrawSceneComponentsWithCamera(gameTime, camera, includeSkybox: false);
            _debugDrawComponent?.Draw(gameTime, camera);
        }
        finally
        {
            _underwaterPostProcessRenderer.EndCapture();
            RestoreBackBufferViewport(viewport);
        }
        GraphicsDevice.ClearViewport(viewport.X, viewport.Y, width, height, clearColor);
        _underwaterPostProcessRenderer.Draw(camera, settings, gameTime.TotalSeconds, width, height);
        _underwaterTicks += Stopwatch.GetTimestamp() - start;
        return true;
    }

    private bool TryResolveUnderwaterSettings(OrbitCamera camera, out UnderwaterPostProcessSettings settings)
    {
        settings = default;
        float nearestDepth = float.MaxValue;
        RuntimeEntity? activeWater = null;
        foreach ((string id, WaterSurfaceComponent component) in _waters)
        {
            RuntimeEntity? waterEntity = _scene.GetEntity(id);
            if (waterEntity is null || !waterEntity.Definition.Water.UnderwaterEffectEnabled
                || !component.Visible || !component.Enabled || !component.TryGetSurfaceHeight(camera.Position, out float surfaceHeight)
                || camera.Position.Y >= surfaceHeight + 0.03f)
            {
                continue;
            }

            float depth = Math.Max(surfaceHeight - camera.Position.Y, 0.001f);
            if (depth < nearestDepth)
            {
                nearestDepth = depth;
                activeWater = _scene.GetEntity(id);
            }
        }

        if (activeWater is null)
        {
            return false;
        }

        WaterSurfaceSettings water = activeWater.Definition.Water;
        settings = new UnderwaterPostProcessSettings(
            ClampVector3(water.UnderwaterTint.ToVector3(), 0.0f, 2.0f),
            ClampVector3(water.UnderwaterFogColor.ToVector3(), 0.0f, 2.0f),
            Math.Clamp(water.UnderwaterFogDensity, 0.0f, 4.0f),
            Math.Max(water.UnderwaterVisibilityDistance, 0.1f),
            Math.Clamp(water.UnderwaterDistortionStrength, 0.0f, 0.05f),
            Math.Clamp(water.UnderwaterCausticsStrength, 0.0f, 1.0f),
            Math.Clamp(water.UnderwaterBubbleStrength, 0.0f, 1.0f),
            nearestDepth);
        return true;
    }

    private static Vector3 ClampVector3(Vector3 value, float min, float max)
        => new(Math.Clamp(value.X, min, max), Math.Clamp(value.Y, min, max), Math.Clamp(value.Z, min, max));

    private RenderTextureState GetOrCreateRenderTexture(string name)
    {
        if (!_renderTextures.TryGetValue(name, out RenderTextureState? state))
        {
            state = new RenderTextureState
            {
                Target = GraphicsDevice.CreateRenderTarget($"Android-{name}"),
                RefreshRequested = true
            };
            _renderTextures[name] = state;
        }
        return state;
    }

    private RenderTextureSettings? FindRenderTextureSettings(string idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName)) return null;
        return _scene.Definition.RenderTextures.FirstOrDefault(settings =>
            string.Equals(settings.Id, idOrName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(settings.Name, idOrName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldRenderRenderTexture(RenderTextureSettings settings, RenderTextureState state, double nowSeconds)
    {
        if (state.RefreshRequested) return true;
        return NormalizeRefreshMode(settings.RefreshMode) switch
        {
            "on_demand" => double.IsNegativeInfinity(state.LastRenderedSeconds),
            "fixed_rate" => nowSeconds - state.LastRenderedSeconds >= Math.Max(settings.RefreshIntervalSeconds, 0.01f),
            _ => true
        };
    }

    private static AndroidRenderTextureInfo ToRenderTextureInfo(RenderTextureSettings settings, RenderTextureState state)
        => new(settings.Id, settings.Name, state.Target.Width, state.Target.Height, NormalizeRefreshMode(settings.RefreshMode),
            Math.Max(settings.RefreshIntervalSeconds, 0.01f), !double.IsNegativeInfinity(state.LastRenderedSeconds), state.LastRenderedSeconds);

    private static string NormalizeRenderTextureName(string textureReference)
    {
        string normalized = (textureReference ?? string.Empty).Trim();
        if (normalized.StartsWith("rt:", StringComparison.OrdinalIgnoreCase)) normalized = normalized[3..];
        return normalized.Trim();
    }

    private static string NormalizeRefreshMode(string refreshMode)
    {
        string normalized = (refreshMode ?? string.Empty).Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        return normalized switch
        {
            "manual" or "on_demand" or "ondemand" => "on_demand",
            "fixed_rate" or "fixedrate" or "interval" => "fixed_rate",
            _ => "every_frame"
        };
    }

    private static void ApplyCameraSettings(OrbitCamera target, CameraSettings settings, int width, int height)
    {
        target.Width = Math.Max(width, 1);
        target.Height = Math.Max(height, 1);
        target.SetLookAt(settings.Position.ToVector3(), settings.Target.ToVector3(),
            settings.VmdHasUp ? settings.VmdUp.ToVector3() : Vector3.UnitY);
        target.Fov = Math.Clamp(settings.Fov, 1.0f, 90.0f);
        target.NearClipPlane = settings.NearClipPlane;
        target.FarClipPlane = settings.FarClipPlane;
        target.ProjectionMode = string.Equals(settings.ProjectionMode, "orthographic", StringComparison.OrdinalIgnoreCase)
            ? CameraProjectionMode.Orthographic
            : CameraProjectionMode.Perspective;
        target.OrthographicSize = settings.OrthographicSize;
    }

    private void RefreshLights()
    {
        _pointLights.Clear();
        _spotLights.Clear();
        int pointShadowCount = 0;
        foreach (RuntimeEntity light in _scene.PointLights)
        {
            PointLightData data = new(light.Position, light.LightColor, light.LightIntensity, light.LightRange, light.Enabled,
                light.CastsShadows && pointShadowCount < _renderPolicy.PointShadowCount);
            if (PointLightPacking.IsValid(data) && data.CastShadows) pointShadowCount++;
            _pointLights.Add(data);
        }
        int spotShadowCount = 0;
        foreach (RuntimeEntity light in _scene.SpotLights)
        {
            SpotLightData data = new(
                light.Position, light.SpotDirection, light.LightColor, light.LightIntensity, light.LightRange,
                light.SpotInnerConeAngleDegrees, light.SpotOuterConeAngleDegrees, light.Enabled,
                light.CastsShadows && spotShadowCount < _renderPolicy.SpotShadowCount);
            if (SpotLightPacking.IsValid(data) && data.CastShadows) spotShadowCount++;
            _spotLights.Add(data);
        }
    }

    private void ApplyEntity(RuntimeEntity entity, PmxModelComponent model, bool includeMotions)
    {
        GameEntity definition = entity.Definition;
        model.Position = entity.Position;
        model.Scale = entity.Scale;
        model.Rotation = ToQuaternion(entity.RotationDegrees);
        model.Visible = entity.Visible;
        AndroidPmxPlaybackSync.Apply(definition, model, initialize: includeMotions);
        model.EnableEdge = definition.EnableEdge;
        model.EnableShadow = definition.EnableShadow;
        model.ReceiveShadow = definition.ReceiveShadow;
        model.ReceiveShadowMode = definition.ReceiveShadowMode;
        model.DrawShadowInMainPass = definition.DrawShadowInMainPass;
        if (includeMotions && definition.MotionLayers.Count != 0)
        {
            model.SetMotionLayers(definition.MotionLayers
                .Where(layer => !string.IsNullOrWhiteSpace(layer.Path))
                .Select(layer => new MotionLayerDefinition(
                    ResolvePath(layer.Path), layer.Weight, layer.ResetPhysicsOnLoop)));
        }
    }

    private static void ApplyEntity(RuntimeEntity entity, ParticleSystemComponent component, bool resetParticles)
    {
        component.Position = entity.Position;
        component.Enabled = entity.Definition.IsPlaying;
        component.Visible = entity.Visible && entity.Definition.IsPlaying;
        component.SimulationSpeed = Math.Clamp(entity.Definition.Particle.SimulationSpeed, 0.0f, 10.0f);
        component.Opacity = Math.Clamp(entity.Definition.Particle.Opacity, 0.0f, 1.0f);
        if (resetParticles) component.ApplySettings(ToParticleSettings(entity.Definition.Particle), true);
    }

    private static void ApplyEntity(RuntimeEntity entity, WaterSurfaceComponent component)
    {
        WaterSurfaceSettings settings = entity.Definition.Water;
        component.Position = entity.Position;
        component.Scale = entity.Scale;
        component.Rotation = ToQuaternion(entity.RotationDegrees);
        component.Enabled = entity.Definition.IsPlaying;
        component.Visible = entity.Visible && entity.Definition.IsPlaying;
        component.Alpha = settings.Alpha;
        component.AnimationSpeed = settings.AnimationSpeed;
        component.NormalTiling = Math.Max(settings.NormalTiling, 0.001f);
        component.GerstnerWavesEnabled = settings.GerstnerWavesEnabled;
        component.GerstnerWaveCount = settings.GerstnerWaveCount;
        component.GerstnerAmplitude = settings.GerstnerAmplitude;
        component.GerstnerWavelength = settings.GerstnerWavelength;
        component.GerstnerSpeed = settings.GerstnerSpeed;
        component.GerstnerSteepness = settings.GerstnerSteepness;
        component.GerstnerDirectionDegrees = settings.GerstnerDirectionDegrees;
        component.DeepColor = settings.DeepColor.ToVector3();
        component.ReflectionTint = settings.ReflectionTint.ToVector3();
        component.SkyReflectionStrength = settings.SkyReflectionStrength;
        component.MirrorReflectionEnabled = settings.MirrorReflectionEnabled;
        component.RippleLifetimeSeconds = Math.Max(0.05f, settings.RippleLifetimeSeconds);
        component.MirrorReflectionSamples = settings.MirrorReflectionSamples;
        component.RippleWaveSpeed = settings.RippleWaveSpeed;
        component.RippleFrequency = Math.Max(0.0f, settings.RippleFrequency);
        component.RippleNormalStrength = Math.Max(0.0f, settings.RippleNormalStrength);
    }

    private void ApplyEntity(RuntimeEntity entity, TexturedPlaneComponent component)
    {
        TexturedPlaneSettings settings = entity.Definition.Plane;
        component.Position = entity.Position;
        component.Rotation = ToQuaternion(entity.RotationDegrees);
        component.Scale = entity.Scale;
        component.Visible = entity.Visible && entity.Definition.IsPlaying;
        component.TexturePath = ResolvePlaneTexture(entity);
        component.Width = Math.Max(settings.Width, 0.001f);
        component.Height = Math.Max(settings.Height, 0.001f);
        component.Billboard = settings.Billboard;
        component.Tint = settings.Tint.ToVector4();
        component.Opacity = settings.Opacity;
        component.ReceiveShadow = settings.ReceiveShadow;
        component.MirrorReflectionEnabled = settings.MirrorReflectionEnabled;
        component.MirrorReflectionStrength = settings.MirrorReflectionStrength;
        component.MirrorReflectionSamples = settings.MirrorReflectionSamples;
    }

    internal PmxModelComponent? GetPmxModel(string idOrName) => FindModel(idOrName);
    internal OrbitCamera Camera => _camera;
    internal RuntimeScene Scene => _scene;

    internal bool TryGetBubblePosition(RuntimeDialogueBubble bubble, int canvasWidth, int canvasHeight, out Vector2 position)
    {
        position = default;
        if (!IsReady || canvasWidth <= 0 || canvasHeight <= 0) return false;
        Vector3? anchor = null;
        if (string.Equals(bubble.AnchorMode, "entity", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeEntity? entity = _scene.GetEntity(bubble.AnchorEntity);
            if (entity is null) return false;
            PmxModelComponent? model = FindModel(entity.Id);
            anchor = model?.IsLoaded == true
                ? AndroidDialogueBubbleLayout.ModelAnchor(model.BoundsMin, model.BoundsMax, model.World, bubble.UseEntityTopAnchor)
                : entity.Position;
        }

        int width = Math.Max(GraphicsDevice.BackBufferSize.X, 1);
        int height = Math.Max(GraphicsDevice.BackBufferSize.Y, 1);
        RuntimeCamera runtimeCamera = _scene.MainCamera;
        RuntimeViewport viewport = ResolveViewport(runtimeCamera, width, height);
        OrbitCamera camera = ResolveScreenCamera(runtimeCamera, viewport.Width, viewport.Height);
        float scaleX = (float)canvasWidth / width, scaleY = (float)canvasHeight / height;
        LayoutRect canvasViewport = new(viewport.X * scaleX,
            GraphicsDevice.ResolveLayoutViewportY(viewport.Y, viewport.Height, height) * scaleY,
            viewport.Width * scaleX, viewport.Height * scaleY);
        return AndroidDialogueBubbleLayout.TryResolveAnchor(bubble, anchor, camera.View, camera.Projection,
            canvasViewport, new(canvasWidth, canvasHeight), new(_windowSettings.Width, _windowSettings.Height), out position);
    }

    internal RuntimeMeshCollider? TryCreateMeshCollider(string idOrName, ColliderSettings settings)
    {
        PmxModelComponent? component = FindModel(idOrName);
        if (component?.Model is not { } model || !component.IsLoaded) return null;
        unsafe
        {
            int vertexCount = model.GetVertexCount();
            int indexCount = model.GetIndexCount();
            Vector3* positions = model.GetPositions();
            uint* indices = model.GetIndices();
            if (positions is null || indices is null || vertexCount <= 0 || indexCount < 3) return null;
            Vector3 scale = settings.Size.ToVector3();
            Vector3 radians = settings.RotationDegrees.ToVector3() * (MathF.PI / 180.0f);
            Matrix4x4 local = Matrix4x4.CreateScale(scale)
                * Matrix4x4.CreateFromYawPitchRoll(radians.Y, radians.X, radians.Z)
                * Matrix4x4.CreateTranslation(settings.Position.ToVector3());
            Matrix4x4 world = local * component.World;
            List<RuntimeMeshTriangle> triangles = [];
            for (int i = 0; i + 2 < indexCount; i += 3)
            {
                uint ia = indices[i], ib = indices[i + 1], ic = indices[i + 2];
                if (ia >= vertexCount || ib >= vertexCount || ic >= vertexCount) continue;
                Vector3 a = Vector3.Transform(positions[(int)ia], world);
                Vector3 b = Vector3.Transform(positions[(int)ib], world);
                Vector3 c = Vector3.Transform(positions[(int)ic], world);
                if (Vector3.Cross(b - a, c - a).LengthSquared() > 0.000001f) triangles.Add(new RuntimeMeshTriangle(a, b, c));
            }
            return triangles.Count == 0 ? null : new RuntimeMeshCollider(triangles);
        }
    }

    internal Matrix4x4? TryGetNodeWorld(string idOrName, string nodeName)
        => FindModel(idOrName)?.TryGetNodeWorld(nodeName, out Matrix4x4 world) == true ? world : null;

    private PmxModelComponent? FindModel(string idOrName)
    {
        if (_models.TryGetValue(idOrName, out PmxModelComponent? model)) return model;
        RuntimeEntity? entity = _scene.GetEntity(idOrName);
        return entity is null ? null : _models.GetValueOrDefault(entity.Id);
    }

    private string ResolvePlaneTexture(RuntimeEntity entity)
    {
        string path = !string.IsNullOrWhiteSpace(entity.Definition.Plane.TexturePath)
            ? entity.Definition.Plane.TexturePath
            : entity.Definition.AssetPath;
        return ResolvePath(path);
    }

    private string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        string normalized = GameProjectPath.NormalizePathText(path);
        if (normalized.StartsWith("rt:", StringComparison.OrdinalIgnoreCase)) return normalized;
        if (normalized.StartsWith("app:", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(AndroidBundledResourceStore.RootDirectory))
        {
            string relative = normalized["app:".Length..].TrimStart('/', '\\');
            string bundledPath = ResolveCaseInsensitivePath(Path.Combine(AndroidBundledResourceStore.RootDirectory, relative));
            if (File.Exists(bundledPath)) return bundledPath;
        }

        string projectPath = GameProjectPath.ToAbsolute(_projectDirectory, normalized);
        if (File.Exists(projectPath)) return projectPath;

        // Particle presets and other engine-owned assets are commonly stored as
        // short names (for example "Sakura.png"). Match the desktop loader and
        // Android GLES path by resolving them from the extracted Resources tree
        // before allowing the component to fall back to a generated texture.
        string fileName = Path.GetFileName(normalized);
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            string? bundled = BundledAssetPathResolver.TryResolveFile("Resources", "Particles", fileName)
                ?? BundledAssetPathResolver.TryResolveFile(fileName);
            if (bundled is not null) return bundled;
        }

        return projectPath;
    }

    private static string ResolveCaseInsensitivePath(string path)
    {
        if (File.Exists(path)) return path;
        string? directory = Path.GetDirectoryName(path);
        string fileName = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName) || !Directory.Exists(directory))
        {
            return path;
        }

        string? match = Directory.EnumerateFiles(directory)
            .FirstOrDefault(candidate => string.Equals(Path.GetFileName(candidate), fileName, StringComparison.OrdinalIgnoreCase));
        return match ?? path;
    }

    private static Quaternion ToQuaternion(Vector3 degrees)
    {
        const float radians = MathF.PI / 180.0f;
        return Quaternion.CreateFromYawPitchRoll(degrees.Y * radians, degrees.X * radians, degrees.Z * radians);
    }

    private static ParticleSystemSettings ToParticleSettings(ParticleEntitySettings settings)
    {
        ParticleSystemSettings result = new()
        {
            Name = string.IsNullOrWhiteSpace(settings.Preset) ? "Particles" : settings.Preset,
            CastShadows = settings.CastShadows,
            ParticleCount = settings.ParticleCount,
            SpawnBoxHalfExtents = settings.SpawnBoxHalfExtents.ToVector3(),
            BaseVelocity = settings.BaseVelocity.ToVector3(),
            VelocityJitter = settings.VelocityJitter.ToVector3(),
            Acceleration = settings.Acceleration.ToVector3(),
            MinLifetime = settings.MinLifetime,
            MaxLifetime = settings.MaxLifetime,
            MinSize = settings.MinSize,
            MaxSize = settings.MaxSize,
            StartSizeScale = settings.StartSizeScale,
            EndSizeScale = settings.EndSizeScale,
            WidthScale = settings.WidthScale,
            HeightScale = settings.HeightScale,
            MinRotationSpeedRadians = settings.MinRotationSpeedRadians,
            MaxRotationSpeedRadians = settings.MaxRotationSpeedRadians,
            StartColor = settings.StartColor.ToVector4(),
            EndColor = settings.EndColor.ToVector4(),
            RandomizeInitialAge = settings.RandomizeInitialAge,
            BlendMode = string.Equals(settings.BlendMode, "additive", StringComparison.OrdinalIgnoreCase)
                ? ParticleBlendMode.Additive
                : ParticleBlendMode.Alpha,
            OrientationMode = string.Equals(settings.OrientationMode, "velocityAligned", StringComparison.OrdinalIgnoreCase)
                || string.Equals(settings.OrientationMode, "velocity_aligned", StringComparison.OrdinalIgnoreCase)
                    ? ParticleOrientationMode.VelocityAligned
                    : ParticleOrientationMode.Billboard,
            TexturePreset = settings.TexturePreset.Trim().ToLowerInvariant() switch
            {
                "streak" => ParticleTexturePreset.Streak,
                "flame" => ParticleTexturePreset.Flame,
                _ => ParticleTexturePreset.SoftCircle
            },
            TexturePath = string.IsNullOrWhiteSpace(settings.TexturePath) ? null : settings.TexturePath.Trim(),
            UseTextureColor = settings.UseTextureColor,
            PreventDarkening = settings.PreventDarkening
        };
        result.Validate();
        return result;
    }

    public override bool ShouldDrawComponent(DrawableGameComponent component)
    {
        if (!IsReady) return ReferenceEquals(component, _loadingScreen);
        // World and screen components are rendered explicitly above so that
        // each configured camera receives its own viewport.
        return component is not (PmxModelComponent or TexturedPlaneComponent
            or ParticleSystemComponent or WaterSurfaceComponent or SkyboxComponent
            or AndroidSpriteComponent or AndroidRuntimeDebugDrawComponent);
    }

    private void OnWindowCommand(RuntimeWindowCommand command)
    {
        if (command.Operation == "timing")
            AnimationTimingMode = GameProjectTiming.NormalizeMode(command.Text) == GameProjectTiming.FrameRateDependent
                ? AnimationTimingMode.FrameRateDependent : AnimationTimingMode.TimeSynchronized;
    }

    private static GameOptions CreateOptions(GameProject project, Vector2D<int> size, GraphicsBackend backend)
    {
        LightingSettings lighting = project.Scene.Lighting;
        return new GameOptions
        {
            GraphicsBackend = backend,
            WindowSize = size,
            Samples = ResolveAntiAliasingSamples(project),
            VSync = true,
            ClearColor = AndroidDesktopSpritePolicy.ClearColor(project.Window.DesktopSpriteMode, lighting.ClearColor.ToVector4()),
            TransparentFramebuffer = project.Window.DesktopSpriteMode,
            UseOpenCL = false,
            UseVulkanCompute = project.Runtime.UseVulkanCompute,
            EnableAudio = false,
            AnimationTimingMode = GameProjectTiming.NormalizeMode(project.Window.TimingMode) == GameProjectTiming.FrameRateDependent
                ? AnimationTimingMode.FrameRateDependent
                : AnimationTimingMode.TimeSynchronized
        };
    }

    internal static int ResolveAntiAliasingSamples(GameProject project)
        => AndroidRenderPolicy.Resolve(project.AndroidQuality, project.Window.AntiAliasingSamples).Samples;

    private Vector4 ScreenClearColor(LightingSettings lighting)
        => AndroidDesktopSpritePolicy.ClearColor(_windowSettings.DesktopSpriteMode, lighting.ClearColor.ToVector4());

}
