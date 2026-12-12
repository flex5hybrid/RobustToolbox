using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using OpenToolkit.Graphics.OpenGL4;
using Robust.Client3D.Graphics;
using Robust.Shared.Maths;
using Robust.Shared3D;
using SDL3;

namespace Robust.Client3D;

internal static class NetworkedProgram
{
    private const int InterpolationDelayTicks = 12;

    private const string VertexShaderSource = """
        #version 330 core
        layout(location = 0) in vec3 aPosition;
        layout(location = 1) in vec3 aNormal;
        layout(location = 2) in vec2 aTexCoord;
        uniform mat4 uModel;
        uniform mat4 uMvp;
        out vec3 vNormal;
        out vec2 vTexCoord;
        void main()
        {
            vNormal = mat3(transpose(inverse(uModel))) * aNormal;
            vTexCoord = aTexCoord;
            gl_Position = uMvp * vec4(aPosition, 1.0);
        }
        """;

    private const string FragmentShaderSource = """
        #version 330 core
        in vec3 vNormal;
        in vec2 vTexCoord;
        uniform vec3 uTint;
        uniform vec4 uBaseColorFactor;
        uniform sampler2D uBaseColorTexture;
        uniform int uUseTexture;
        uniform int uUseLighting;
        out vec4 fragColor;
        void main()
        {
            vec4 baseColor = vec4(uTint, 1.0) * uBaseColorFactor;
            if (uUseTexture != 0)
                baseColor *= texture(uBaseColorTexture, vTexCoord);

            float lighting = 1.0;
            if (uUseLighting != 0)
            {
                vec3 normal = normalize(vNormal);
                vec3 lightDirection = normalize(vec3(-0.35, -0.45, 0.82));
                lighting = 0.28 + 0.72 * max(dot(normal, lightDirection), 0.0);
            }

            fragColor = vec4(baseColor.rgb * lighting, baseColor.a);
        }
        """;

    [STAThread]
    public static unsafe int Main(string[] args)
    {
        if (HasArgument(args, "--offline"))
            return Program.Main(args);

        using var perf = Perf3D.Start("client");
        var launch = Perf3D.Now;
        var cycle = HasArgument(args, "--perf-cycle");
        var seconds = ReadNullableInteger(args, "--perf-seconds=");
        var reloads = ReadInteger(args, "--reloads=", 0);
        var host = ReadString(args, "--host=", "127.0.0.1");
        var port = ReadInteger(args, "--port=", NetworkProtocol3D.DefaultPort);
        var frameLimit = ReadNullableInteger(args, "--frames=");
        var autoPlay = HasArgument(args, "--autoplay");
        var screenshotPath = ReadString(args, "--screenshot=", string.Empty);

        using var connectCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var network = NetworkClient3D.ConnectAsync(host, port, connectCancellation.Token)
            .GetAwaiter()
            .GetResult();

        Perf3D.Mark("connect", launch);
        var reading = Perf3D.Now;
        ClientWorldSession3D worldSession;
        try
        {
            worldSession = ClientWorldSession3D.LoadAndVerify(network.WorldResource, network.WorldSha256);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Failed to load authoritative 3D world: {exception}");
            return 1;
        }

        Perf3D.Mark("world", reading);
        var setup = Perf3D.Now;
        var worldDefinition = worldSession.Definition;
        Console.WriteLine(
            $"Connected to Server3D at {host}:{port} as player {network.PlayerId}; " +
            $"fixedDelta={network.FixedDelta:F6}");
        Console.WriteLine(
            $"World loaded: {worldDefinition.Name} ({worldSession.Identity.ResourcePath}, " +
            $"sha256={worldSession.Identity.Sha256})");

        if (!SDL.SDL_Init(SDL.SDL_InitFlags.SDL_INIT_VIDEO | SDL.SDL_InitFlags.SDL_INIT_EVENTS))
        {
            Console.Error.WriteLine($"SDL initialization failed: {SDL.SDL_GetError()}");
            return 1;
        }

        IntPtr window = IntPtr.Zero;
        IntPtr context = IntPtr.Zero;
        uint vertexArray = 0;
        uint vertexBuffer = 0;
        uint program = 0;
        WorldSceneRenderer3D? worldRenderer = null;

        try
        {
            SDL.SDL_GL_SetAttribute(SDL.SDL_GLAttr.SDL_GL_CONTEXT_MAJOR_VERSION, 3);
            SDL.SDL_GL_SetAttribute(SDL.SDL_GLAttr.SDL_GL_CONTEXT_MINOR_VERSION, 3);
            SDL.SDL_GL_SetAttribute(
                SDL.SDL_GLAttr.SDL_GL_CONTEXT_PROFILE_MASK,
                SDL.SDL_GL_CONTEXT_PROFILE_CORE);
            SDL.SDL_GL_SetAttribute(
                SDL.SDL_GLAttr.SDL_GL_CONTEXT_FLAGS,
                SDL.SDL_GL_CONTEXT_FORWARD_COMPATIBLE_FLAG);
            SDL.SDL_GL_SetAttribute(SDL.SDL_GLAttr.SDL_GL_DOUBLEBUFFER, 1);
            SDL.SDL_GL_SetAttribute(SDL.SDL_GLAttr.SDL_GL_DEPTH_SIZE, 24);

            window = SDL.SDL_CreateWindow(
                $"RussianCM 3D - {worldDefinition.Name} - player {network.PlayerId}",
                1280,
                720,
                SDL.SDL_WindowFlags.SDL_WINDOW_OPENGL | SDL.SDL_WindowFlags.SDL_WINDOW_RESIZABLE |
                (HasArgument(args, "--perf-hidden") ? SDL.SDL_WindowFlags.SDL_WINDOW_HIDDEN : 0));
            if (window == IntPtr.Zero)
                throw new InvalidOperationException($"Window creation failed: {SDL.SDL_GetError()}");

            context = SDL.SDL_GL_CreateContext(window);
            if (context == IntPtr.Zero)
                throw new InvalidOperationException($"OpenGL context creation failed: {SDL.SDL_GetError()}");
            if (!SDL.SDL_GL_MakeCurrent(window, context))
                throw new InvalidOperationException($"OpenGL context activation failed: {SDL.SDL_GetError()}");

            GL.LoadBindings(new SdlBindingsContext());
            SDL.SDL_GL_SetSwapInterval(HasArgument(args, "--swap=0") ? 0 : 1);
            Perf3D.Mark("context", setup);
            using var timers = Perf3D.Enabled ? new GpuTimers3D() : null;
            if (Perf3D.Enabled)
            {
                SDL.SDL_GL_GetSwapInterval(out var swap);
                Console.WriteLine($"Renderer={GL.GetString(StringName.Renderer)}, GL={GL.GetString(StringName.Version)}, swap={swap}");
            }

            program = CreateProgram(VertexShaderSource, FragmentShaderSource);
            var shader = new ShaderLocations3D(
                GL.GetUniformLocation((int) program, "uModel"),
                GL.GetUniformLocation((int) program, "uMvp"),
                GL.GetUniformLocation((int) program, "uTint"),
                GL.GetUniformLocation((int) program, "uBaseColorFactor"),
                GL.GetUniformLocation((int) program, "uBaseColorTexture"),
                GL.GetUniformLocation((int) program, "uUseTexture"),
                GL.GetUniformLocation((int) program, "uUseLighting"));
            if (!shader.IsValid)
                throw new InvalidOperationException("Networked 3D material shader uniforms are missing.");

            var vertices = CreateCubeVertices();
            GL.GenVertexArrays(1, out vertexArray);
            GL.GenBuffers(1, out vertexBuffer);
            GL.BindVertexArray(vertexArray);
            GL.BindBuffer(BufferTarget.ArrayBuffer, vertexBuffer);
            fixed (float* vertexPointer = vertices)
            {
                GL.BufferData(
                    BufferTarget.ArrayBuffer,
                    vertices.Length * sizeof(float),
                    (IntPtr) vertexPointer,
                    BufferUsageHint.StaticDraw);
            }

            GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), 0);
            GL.EnableVertexAttribArray(0);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Less);
            GL.ClearColor(0.025f, 0.035f, 0.065f, 1f);

            GL.UseProgram(program);
            GL.Uniform1(shader.BaseColorTexture, 0);
            for (var i = 0; i < reloads; i++)
            {
                using (var probe = new WorldSceneRenderer3D(worldDefinition)) { }
                Perf3D.Memory(i, 0);
            }
            var loading = Perf3D.Now;
            worldRenderer = new WorldSceneRenderer3D(worldDefinition);
            Perf3D.Mark("load", loading, value: worldDefinition.Objects.Count);

            var interactive = frameLimit is null && !autoPlay;
            if (interactive && !SDL.SDL_SetWindowRelativeMouseMode(window, true))
                Console.Error.WriteLine($"Relative mouse mode unavailable: {SDL.SDL_GetError()}");

            var predictor = new PredictedPlayer3D(
                worldDefinition.GetPlayerSpawnPosition(network.PlayerId),
                worldDefinition.CollisionBounds);
            var remotePlayers = new Dictionary<int, RemoteSnapshotBuffer3D>();
            long latestServerTick = 0;

            var yaw = MathF.PI;
            var pitch = -0.34f;
            var moveForward = false;
            var moveBackward = false;
            var moveLeft = false;
            var moveRight = false;
            var jumpRequested = false;
            var autoPlayTime = 0f;
            var autoJumpSent = false;
            var previousTimestamp = Stopwatch.GetTimestamp();
            var simulationAccumulator = 0f;
            var frame = 0;
            var running = true;
            var elapsed = Stopwatch.StartNew();
            var lastSwap = Perf3D.Now;
            var inputTick = 0;

            Console.WriteLine("Controls: WASD move, mouse look, Space jump, Escape quit");

            while (running && network.Connected)
            {
                var cpuStart = Perf3D.Now;
                while (SDL.SDL_PollEvent(out var ev))
                {
                    var type = (SDL.SDL_EventType) ev.type;
                    if (type is SDL.SDL_EventType.SDL_EVENT_QUIT or
                        SDL.SDL_EventType.SDL_EVENT_WINDOW_CLOSE_REQUESTED)
                    {
                        running = false;
                    }

                    if (type == SDL.SDL_EventType.SDL_EVENT_MOUSE_MOTION && interactive)
                    {
                        yaw += ev.motion.xrel * 0.0025f;
                        pitch = Math.Clamp(pitch - ev.motion.yrel * 0.0025f, -1.15f, 0.45f);
                    }

                    if (type is SDL.SDL_EventType.SDL_EVENT_KEY_DOWN or SDL.SDL_EventType.SDL_EVENT_KEY_UP)
                    {
                        var pressed = type == SDL.SDL_EventType.SDL_EVENT_KEY_DOWN;
                        switch (ev.key.scancode)
                        {
                            case SDL.SDL_Scancode.SDL_SCANCODE_W:
                                moveForward = pressed;
                                break;
                            case SDL.SDL_Scancode.SDL_SCANCODE_S:
                                moveBackward = pressed;
                                break;
                            case SDL.SDL_Scancode.SDL_SCANCODE_A:
                                moveLeft = pressed;
                                break;
                            case SDL.SDL_Scancode.SDL_SCANCODE_D:
                                moveRight = pressed;
                                break;
                            case SDL.SDL_Scancode.SDL_SCANCODE_SPACE when pressed && !ev.key.repeat:
                                jumpRequested = true;
                                break;
                            case SDL.SDL_Scancode.SDL_SCANCODE_ESCAPE when pressed:
                                running = false;
                                break;
                        }
                    }
                }

                var receive = Perf3D.Now;
                var snapshotCount = 0;
                while (network.TryReadSnapshot(out var snapshot))
                {
                    snapshotCount++;
                    if (latestServerTick != 0 && snapshot.ServerTick != latestServerTick + 6)
                        Perf3D.Mark("snapshot_gap", 0, snapshot.ServerTick, frame+1, value: latestServerTick);
                    latestServerTick = Math.Max(latestServerTick, snapshot.ServerTick);
                    var activeRemotePlayers = new HashSet<int>();

                    foreach (var player in snapshot.Players)
                    {
                        if (player.PlayerId == network.PlayerId)
                        {
                            var reconcile = Perf3D.Now;
                            var old = predictor.Position;
                            predictor.Reconcile(player);
                            if (Perf3D.Enabled)
                            {
                                Perf3D.Mark("reconcile", reconcile, snapshot.ServerTick, frame+1, player.PlayerId, predictor.PendingInputCount);
                                Perf3D.Mark("correction_um", 0, snapshot.ServerTick, frame+1, player.PlayerId,
                                    (long)(Vector3.Distance(old, predictor.Position) * 1_000_000));
                            }
                            continue;
                        }

                        activeRemotePlayers.Add(player.PlayerId);
                        if (!remotePlayers.TryGetValue(player.PlayerId, out var buffer))
                        {
                            buffer = new RemoteSnapshotBuffer3D();
                            remotePlayers.Add(player.PlayerId, buffer);
                        }

                        buffer.Push(snapshot.ServerTick, player);
                    }

                    foreach (var staleId in remotePlayers.Keys.Where(id => !activeRemotePlayers.Contains(id)).ToArray())
                        remotePlayers.Remove(staleId);
                }

                Perf3D.Mark("receive", receive, latestServerTick, frame+1, value: snapshotCount);
                var predict = Perf3D.Now;
                var currentTimestamp = Stopwatch.GetTimestamp();
                var frameTime = Math.Min(
                    (currentTimestamp - previousTimestamp) / (float) Stopwatch.Frequency,
                    0.1f);
                previousTimestamp = currentTimestamp;
                simulationAccumulator += frameTime;

                var forward = new Vector2(MathF.Sin(yaw), MathF.Cos(yaw));
                var right = new Vector2(forward.Y, -forward.X);
                var movement = forward * ((moveForward ? 1f : 0f) - (moveBackward ? 1f : 0f)) +
                               right * ((moveRight ? 1f : 0f) - (moveLeft ? 1f : 0f));

                var stepsInFrame = 0;
                while (simulationAccumulator >= network.FixedDelta)
                {
                    var stepMovement = movement;
                    var stepJump = jumpRequested;
                    if (cycle)
                    {
                        var phase = inputTick++ % 1200;
                        stepMovement = (phase / 240) switch
                        {
                            0 => Vector2.UnitY,
                            1 => Vector2.UnitX,
                            2 => -Vector2.UnitY,
                            3 => -Vector2.UnitX,
                            _ => Vector2.Zero,
                        };
                        stepJump = phase is 60 or 660;
                    }
                    else if (autoPlay)
                    {
                        autoPlayTime += network.FixedDelta;
                        stepMovement = autoPlayTime switch
                        {
                            < 1.2f => forward,
                            < 2.2f => right,
                            _ => Vector2.Zero,
                        };
                        stepJump = !autoJumpSent && autoPlayTime >= 0.35f;
                        autoJumpSent |= stepJump;
                    }

                    var input = predictor.Step(stepMovement, stepJump, yaw, network.FixedDelta);
                    if (!network.QueueInput(input))
                        Perf3D.Mark("input_rejected", 0, latestServerTick, frame+1, value: (long)input.Sequence);
                    Perf3D.Mark("sequence", 0, latestServerTick, frame+1, value: (long)input.Sequence);
                    jumpRequested = false;
                    simulationAccumulator -= network.FixedDelta;
                    stepsInFrame++;
                }

                Perf3D.Mark("frame_steps", 0, latestServerTick, frame+1, value: stepsInFrame);
                Perf3D.Mark("prediction", predict, latestServerTick, frame+1, value: predictor.PendingInputCount);
                SDL.SDL_GetWindowSizeInPixels(window, out var width, out var height);
                if (frame == 0 && Perf3D.Enabled)
                    Console.WriteLine($"Framebuffer={width}x{height}");
                if (width <= 0 || height <= 0)
                    continue;

                var gpuActive = timers?.Begin(frame+1) == true;
                var cameraStart = Perf3D.Now;
                GL.Viewport(0, 0, width, height);
                GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

                var horizontalLook = MathF.Cos(pitch);
                var lookDirection = Vector3.Normalize(new Vector3(
                    MathF.Sin(yaw) * horizontalLook,
                    MathF.Cos(yaw) * horizontalLook,
                    MathF.Sin(pitch)));
                var cameraTarget = predictor.Position + Vector3.UnitZ * 0.35f;
                var cameraDirection = -lookDirection;
                var cameraDistance = ResolveCameraDistance(
                    cameraTarget,
                    cameraDirection,
                    3.5f,
                    worldDefinition.CollisionBounds);
                var camera = cameraTarget + cameraDirection * cameraDistance;
                var view = Matrix4x4.CreateLookAt(camera, cameraTarget, Vector3.UnitZ);
                var projection = Matrix4x4.CreatePerspectiveFieldOfView(
                    MathF.PI / 3f,
                    width / (float) height,
                    0.05f,
                    100f);

                GL.UseProgram(program);
                Perf3D.Mark("camera", cameraStart, latestServerTick, frame+1, value: (long)(cameraDistance*1_000_000));
                var drawing = Perf3D.Now;
                DrawWorld(
                    worldDefinition,
                    worldRenderer,
                    vertexArray,
                    shader,
                    view,
                    projection);
                GL.BindVertexArray(vertexArray);
                DrawPlayer(
                    predictor.Position,
                    predictor.FacingYaw,
                    new Vector3(1f, 0.25f, 0.08f),
                    new Vector3(1f, 0.58f, 0.22f),
                    shader,
                    view,
                    projection);

                var drawnPlayers = 1;
                var renderTick = Math.Max(0d, latestServerTick - InterpolationDelayTicks);
                foreach (var buffer in remotePlayers.Values)
                {
                    if (!buffer.TrySample(renderTick, network.FixedDelta, out var remote))
                        continue;

                    drawnPlayers++;
                    if (Perf3D.Enabled)
                        Perf3D.Mark("remote_x_um", 0, latestServerTick, frame+1, remote.PlayerId, (long)(remote.Position.X*1_000_000));
                    DrawPlayer(
                        remote.Position,
                        remote.FacingYaw,
                        new Vector3(0.08f, 0.65f, 1f),
                        new Vector3(0.35f, 0.9f, 1f),
                        shader,
                        view,
                        projection);
                }

                if (gpuActive)
                    timers!.End();
                Perf3D.Mark("draw", drawing, latestServerTick, frame+1, value: worldDefinition.Objects.Count + drawnPlayers*2);
                Perf3D.Mark("cpu", cpuStart, latestServerTick, frame+1);
                if (!string.IsNullOrEmpty(screenshotPath) &&
                    (frameLimit is null ? frame == 0 : frame + 1 >= frameLimit.Value))
                {
                    SaveFramebuffer(Path.GetFullPath(screenshotPath), width, height);
                    screenshotPath = string.Empty;
                }

                var swapStart = Perf3D.Now;
                SDL.SDL_GL_SwapWindow(window);
                var presented = Perf3D.Now;
                frame++;
                Perf3D.Mark("swap", swapStart, latestServerTick, frame, end: presented);
                Perf3D.Mark("frame", lastSwap, latestServerTick, frame, end: presented);
                if (frame == 1)
                    Perf3D.Mark("first_frame", launch, latestServerTick, frame, end: presented);
                if (Perf3D.Enabled && frame % 60 == 1)
                    Perf3D.Memory(latestServerTick, remotePlayers.Count + 1);
                lastSwap = presented;
                if (seconds.HasValue && elapsed.Elapsed.TotalSeconds >= seconds.Value)
                    running = false;
                if (frameLimit is not null && frame >= frameLimit.Value)
                    running = false;
            }

            Console.WriteLine(
                $"Network player {network.PlayerId}: {predictor.Position.X:F3}, {predictor.Position.Y:F3}, " +
                $"{predictor.Position.Z:F3}; pending={predictor.PendingInputCount}; serverTick={latestServerTick}");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
        finally
        {
            worldRenderer?.Dispose();
            if (vertexBuffer != 0)
                GL.DeleteBuffer(vertexBuffer);
            if (vertexArray != 0)
                GL.DeleteVertexArray(vertexArray);
            if (program != 0)
                GL.DeleteProgram(program);
            if (context != IntPtr.Zero)
                SDL.SDL_GL_DestroyContext(context);
            if (window != IntPtr.Zero)
                SDL.SDL_DestroyWindow(window);
            SDL.SDL_Quit();
        }
    }

    private static float ResolveCameraDistance(
        Vector3 target,
        Vector3 direction,
        float desiredDistance,
        IReadOnlyList<Box3> collisionBounds)
    {
        var ray = new Ray3(target, direction);
        var distance = desiredDistance;
        foreach (var bounds in collisionBounds)
        {
            if (ray.TryIntersect(bounds, out var hitDistance) && hitDistance <= desiredDistance)
                distance = MathF.Min(distance, MathF.Max(0.4f, hitDistance - 0.08f));
        }

        return distance;
    }

    private static unsafe void DrawWorld(
        WorldDefinition3D world,
        WorldSceneRenderer3D renderer,
        uint cubeVertexArray,
        ShaderLocations3D shader,
        Matrix4x4 view,
        Matrix4x4 projection)
    {
        foreach (var worldObject in world.Objects)
        {
            var tint = WorldTint(worldObject);
            if (worldObject.ModelPath is not null)
            {
                var model = worldObject.Transform.Matrix;
                var mvp = model * view * projection;
                var mesh = renderer.GetMesh(worldObject.ModelPath);
                GL.UniformMatrix4(shader.Model, 1, false, (float*) &model);
                GL.UniformMatrix4(shader.Mvp, 1, false, (float*) &mvp);
                GL.Uniform3(shader.Tint, tint.X, tint.Y, tint.Z);
                GL.Uniform4(
                    shader.BaseColorFactor,
                    mesh.BaseColorFactor.X,
                    mesh.BaseColorFactor.Y,
                    mesh.BaseColorFactor.Z,
                    mesh.BaseColorFactor.W);
                GL.Uniform1(shader.UseTexture, mesh.HasBaseColorTexture ? 1 : 0);
                GL.Uniform1(shader.UseLighting, 1);
                mesh.BindBaseColorTexture();
                mesh.Draw();
                continue;
            }

            GL.BindVertexArray(cubeVertexArray);
            DrawCube(
                worldObject.Transform,
                tint,
                shader,
                view,
                projection);
        }
    }

    private static Vector3 WorldTint(WorldObjectDefinition3D worldObject)
    {
        if (worldObject.ModelPath is not null)
            return Vector3.One;
        if (worldObject.Id.Equals("floor", StringComparison.OrdinalIgnoreCase))
            return new Vector3(0.18f, 0.24f, 0.3f);
        if (worldObject.Id.StartsWith("wall-", StringComparison.OrdinalIgnoreCase))
            return new Vector3(0.2f, 0.42f, 0.58f);
        return new Vector3(0.25f, 0.55f, 0.75f);
    }

    private static unsafe void DrawPlayer(
        Vector3 position,
        float yaw,
        Vector3 bodyTint,
        Vector3 headTint,
        ShaderLocations3D shader,
        Matrix4x4 view,
        Matrix4x4 projection)
    {
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -yaw);
        DrawCube(
            new SpatialTransform(position - Vector3.UnitZ * 0.2f, rotation, new Vector3(0.62f, 0.42f, 1.2f)),
            bodyTint,
            shader,
            view,
            projection);
        DrawCube(
            new SpatialTransform(position + Vector3.UnitZ * 0.56f, rotation, new Vector3(0.55f)),
            headTint,
            shader,
            view,
            projection);
    }

    private static unsafe void DrawCube(
        SpatialTransform transform,
        Vector3 tint,
        ShaderLocations3D shader,
        Matrix4x4 view,
        Matrix4x4 projection)
    {
        var model = transform.Matrix;
        var mvp = model * view * projection;
        GL.UniformMatrix4(shader.Model, 1, false, (float*) &model);
        GL.UniformMatrix4(shader.Mvp, 1, false, (float*) &mvp);
        GL.Uniform3(shader.Tint, tint.X, tint.Y, tint.Z);
        GL.Uniform4(shader.BaseColorFactor, 1f, 1f, 1f, 1f);
        GL.Uniform1(shader.UseTexture, 0);
        GL.Uniform1(shader.UseLighting, 0);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 36);
    }

    private static uint CreateProgram(string vertexSource, string fragmentSource)
    {
        var vertexShader = CompileShader(ShaderType.VertexShader, vertexSource);
        var fragmentShader = CompileShader(ShaderType.FragmentShader, fragmentSource);
        var shaderProgram = (uint) GL.CreateProgram();

        try
        {
            GL.AttachShader(shaderProgram, vertexShader);
            GL.AttachShader(shaderProgram, fragmentShader);
            GL.LinkProgram(shaderProgram);
            GL.GetProgram(shaderProgram, GetProgramParameterName.LinkStatus, out var linked);
            if (linked != 1)
            {
                throw new InvalidOperationException(
                    $"Networked 3D shader link failed: {GL.GetProgramInfoLog((int) shaderProgram)}");
            }

            return shaderProgram;
        }
        catch
        {
            GL.DeleteProgram(shaderProgram);
            throw;
        }
        finally
        {
            GL.DetachShader(shaderProgram, vertexShader);
            GL.DetachShader(shaderProgram, fragmentShader);
            GL.DeleteShader(vertexShader);
            GL.DeleteShader(fragmentShader);
        }
    }

    private static uint CompileShader(ShaderType type, string source)
    {
        var shader = (uint) GL.CreateShader(type);
        GL.ShaderSource((int) shader, source);
        GL.CompileShader(shader);
        GL.GetShader(shader, ShaderParameter.CompileStatus, out var compiled);
        if (compiled == 1)
            return shader;

        var message = GL.GetShaderInfoLog((int) shader);
        GL.DeleteShader(shader);
        throw new InvalidOperationException($"Networked 3D shader compilation failed: {message}");
    }

    private static float[] CreateCubeVertices()
    {
        return
        [
            -0.5f,-0.5f,-0.5f,  0.5f,-0.5f,-0.5f,  0.5f, 0.5f,-0.5f,
             0.5f, 0.5f,-0.5f, -0.5f, 0.5f,-0.5f, -0.5f,-0.5f,-0.5f,
            -0.5f,-0.5f, 0.5f,  0.5f, 0.5f, 0.5f,  0.5f,-0.5f, 0.5f,
             0.5f, 0.5f, 0.5f, -0.5f,-0.5f, 0.5f, -0.5f, 0.5f, 0.5f,
            -0.5f, 0.5f, 0.5f, -0.5f,-0.5f, 0.5f, -0.5f,-0.5f,-0.5f,
            -0.5f,-0.5f,-0.5f, -0.5f, 0.5f,-0.5f, -0.5f, 0.5f, 0.5f,
             0.5f, 0.5f, 0.5f,  0.5f, 0.5f,-0.5f,  0.5f,-0.5f,-0.5f,
             0.5f,-0.5f,-0.5f,  0.5f,-0.5f, 0.5f,  0.5f, 0.5f, 0.5f,
            -0.5f,-0.5f,-0.5f,  0.5f,-0.5f,-0.5f,  0.5f,-0.5f, 0.5f,
             0.5f,-0.5f, 0.5f, -0.5f,-0.5f, 0.5f, -0.5f,-0.5f,-0.5f,
            -0.5f, 0.5f,-0.5f,  0.5f, 0.5f, 0.5f,  0.5f, 0.5f,-0.5f,
             0.5f, 0.5f, 0.5f, -0.5f, 0.5f,-0.5f, -0.5f, 0.5f, 0.5f,
        ];
    }

    private static unsafe void SaveFramebuffer(string path, int width, int height)
    {
        var stride = (width * 3 + 3) & ~3;
        var pixels = new byte[stride * height];
        GL.PixelStore(PixelStoreParameter.PackAlignment, 4);
        fixed (byte* pixelPointer = pixels)
        {
            GL.ReadPixels(
                0,
                0,
                width,
                height,
                PixelFormat.Bgr,
                PixelType.UnsignedByte,
                (IntPtr) pixelPointer);
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        const int headerSize = 54;
        writer.Write((byte) 'B');
        writer.Write((byte) 'M');
        writer.Write(headerSize + pixels.Length);
        writer.Write(0);
        writer.Write(headerSize);
        writer.Write(40);
        writer.Write(width);
        writer.Write(height);
        writer.Write((short) 1);
        writer.Write((short) 24);
        writer.Write(0);
        writer.Write(pixels.Length);
        writer.Write(2835);
        writer.Write(2835);
        writer.Write(0);
        writer.Write(0);
        writer.Write(pixels);
        Console.WriteLine($"Rendered network frame: {path}");
    }

    private static bool HasArgument(string[] args, string expected)
    {
        return args.Any(argument => string.Equals(argument, expected, StringComparison.OrdinalIgnoreCase));
    }

    private static string ReadString(string[] args, string prefix, string fallback)
    {
        foreach (var argument in args)
        {
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return argument[prefix.Length..];
        }

        return fallback;
    }

    private static int ReadInteger(string[] args, string prefix, int fallback)
    {
        return ReadNullableInteger(args, prefix) ?? fallback;
    }

    private static int? ReadNullableInteger(string[] args, string prefix)
    {
        foreach (var argument in args)
        {
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(argument[prefix.Length..], out var value) && value > 0)
            {
                return value;
            }
        }

        return null;
    }

    private readonly record struct ShaderLocations3D(
        int Model,
        int Mvp,
        int Tint,
        int BaseColorFactor,
        int BaseColorTexture,
        int UseTexture,
        int UseLighting)
    {
        public bool IsValid =>
            Model >= 0 &&
            Mvp >= 0 &&
            Tint >= 0 &&
            BaseColorFactor >= 0 &&
            BaseColorTexture >= 0 &&
            UseTexture >= 0 &&
            UseLighting >= 0;
    }
}
