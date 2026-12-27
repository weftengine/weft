using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Weft.Content.FileSystem;
using Weft.Core.Logging;
using Weft.Graphics;
using Weft.Graphics.Shaders;

namespace Weft.Rendering.Shaders;

/// <summary>The pipelines one build made. Disposing destroys them all; they go through <see cref="Frame.Defer"/> when a rebuild replaces them.</summary>
public sealed class PipelineScope : IDisposable
{
    private readonly List<Pipeline> _pipelines = [];

    /// <summary>Takes ownership of <paramref name="pipeline"/> and returns it.</summary>
    public Pipeline Add(Pipeline pipeline)
    {
        lock (_pipelines)
        {
            _pipelines.Add(pipeline);
        }

        return pipeline;
    }

    public void Dispose()
    {
        lock (_pipelines)
        {
            foreach (Pipeline pipeline in _pipelines)
            {
                pipeline.Dispose();
            }

            _pipelines.Clear();
        }
    }
}

/// <summary>
/// The pipelines a renderer builds from some shader modules, rebuilt when one of them changes (or a module it imports) without stalling the frame. A change starts a build on another thread: the shaders are
/// compiled through the <see cref="ShaderLibrary"/> and the pipelines made, while the renderer carries on with <see cref="Current"/>. The renderer calls <see cref="Apply"/> at the start of a frame; if a
/// build has finished, the new pipelines become current there, and the old ones are destroyed through <see cref="Frame.Defer"/> once the GPU is done with the frames that used them. A build that fails
/// (a shader that does not compile) leaves <see cref="Current"/> as it was, is logged, and shows in <see cref="ShaderLibrary.Errors"/> until a later build works. Changes that arrive during a build
/// start another one right after it. With <c>buildInBackground</c> the first build is not made by the constructor either: <see cref="Current"/> is not there until a build has finished and been applied
/// (<see cref="Ready"/> says), and the renderer shades with something else until then (a material's own shader, which is compiled the first time a material that has one is made).
/// </summary>
/// <typeparam name="T">What the renderer uses: the pipelines, however it arranges them.</typeparam>
public sealed class ReloadablePipelines<T> : IPipelineGroup
    where T : class
{
    private readonly ShaderLibrary _library;
    private readonly string _name;
    private readonly HashSet<string> _modules;
    private readonly Func<PipelineScope, T> _build;
    private readonly object _lock = new();
    private PipelineScope _scope;
    private Task? _task;
    private bool _running;
    private bool _again;
    private (T Value, PipelineScope Scope)? _ready;
    private T? _current;
    private bool _failed;
    private string? _failure;
    private bool _paused;
    private bool _missed;
    private bool _disposed;

    /// <param name="library">Where the modules are loaded from, and which says when they change.</param>
    /// <param name="name">Names the group in logs and in <see cref="ShaderLibrary.Errors"/>.</param>
    /// <param name="modules">The modules this group is built from (<c>shaders://forward.slang</c>); a change to one of them, or to a file it imports, rebuilds the group.</param>
    /// <param name="build">Makes the pipelines, adding each to the scope it is given as soon as it is made. It runs on the calling thread now, and on another one for rebuilds.</param>
    /// <param name="buildInBackground">Starts the first build on another thread and returns at once, instead of running it on the calling thread.</param>
    public ReloadablePipelines(ShaderLibrary library, string name, IReadOnlyList<string> modules, Func<PipelineScope, T> build, bool buildInBackground = false)
    {
        _library = library;
        _name = name;
        _modules = [.. modules.Select(VfsPath.Normalize)];
        _build = build;

        _scope = new PipelineScope();
        if (buildInBackground)
        {
            library.ModulesChanged += OnModulesChanged;
            Invalidate();
            return;
        }

        try
        {
            _current = build(_scope);
        }
        catch
        {
            _scope.Dispose();
            throw;
        }

        library.ModulesChanged += OnModulesChanged;
    }

    /// <summary>What to render with now.</summary>
    /// <exception cref="InvalidOperationException">The first build was started in the background and has not been applied yet (<see cref="Ready"/> is null).</exception>
    public T Current => _current ?? throw new InvalidOperationException($"{_name}: the pipelines are not built yet.");

    /// <summary>What to render with now, or null while the first build, made in the background, has not been applied.</summary>
    public T? Ready => _current;

    /// <summary>Whether a build is running (one that has finished and waits for <see cref="Apply"/> is not).</summary>
    public bool IsBuilding
    {
        get
        {
            lock (_lock)
            {
                return _running;
            }
        }
    }

    /// <summary>
    /// Stops rebuilding when a module changes (for a group nothing uses any more, which is waiting to be freed: a build that starts then would have to be waited for by whoever frees it). A change that arrives meanwhile is
    /// remembered, and <see cref="Resume"/> rebuilds for it.
    /// </summary>
    public void Pause()
    {
        lock (_lock)
        {
            _paused = true;
        }
    }

    /// <summary>Rebuilds when a module changes again, after <see cref="Pause"/>; starts a rebuild now when one changed while it was paused.</summary>
    public void Resume()
    {
        bool missed;
        lock (_lock)
        {
            _paused = false;
            missed = _missed;
            _missed = false;
        }

        if (missed)
        {
            Invalidate();
        }
    }

    /// <summary>How many rebuilds have replaced the first build.</summary>
    public int Rebuilds { get; private set; }

    /// <summary>Starts a rebuild without waiting for a change (tests, or a renderer whose options changed).</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (_running)
            {
                _again = true; // the build in progress is followed by another
                return;
            }

            _running = true;
            _task = Task.Run(Rebuild);
        }
    }

    void IPipelineGroup.Apply(Frame frame) => Apply(frame);

    /// <summary>Call at the start of a frame, on the render thread: if a rebuild has finished, makes it current and defers destroying the old pipelines to <paramref name="frame"/>. Returns true if it did.</summary>
    public bool Apply(Frame frame)
    {
        (T Value, PipelineScope Scope)? ready;
        string? failure;
        bool failed;
        lock (_lock)
        {
            ready = _ready;
            failure = _failure;
            failed = _failed;
            _ready = null;
            _failure = null;
            _failed = false;
        }

        if (failed)
        {
            // The last thing that was built, also when an earlier build that worked is applied now.
            _library.SetError(_name, failure);
            Log.Error("Shaders", $"{_name}: not rebuilt, the last pipelines that worked stay: {failure}");
        }

        if (ready is not { } built)
        {
            return false;
        }

        frame.Defer(_scope);
        _scope = built.Scope;
        bool first = _current is null;
        _current = built.Value;
        if (!failed)
        {
            _library.SetError(_name, null);
        }

        if (!first)
        {
            Rebuilds++;
            Log.Info("Shaders", $"{_name}: pipelines rebuilt");
        }

        return true;
    }

    /// <summary>Waits until the build in progress, and the ones that followed it, are done (tests).</summary>
    public void WaitForPending()
    {
        Task? task;
        lock (_lock)
        {
            task = _task;
        }

        task?.Wait();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
        }

        _library.ModulesChanged -= OnModulesChanged;
        _task?.Wait();
        _ready?.Scope.Dispose();
        _scope.Dispose();
    }

    private void OnModulesChanged(IReadOnlyCollection<string> modules)
    {
        if (!modules.Any(_modules.Contains))
        {
            return;
        }

        lock (_lock)
        {
            if (_paused)
            {
                _missed = true;
                return;
            }
        }

        Invalidate();
    }

    private void Rebuild()
    {
        while (true)
        {
            var scope = new PipelineScope();
            T? value = null;
            string? failure = null;
            try
            {
                value = _build(scope);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Whatever went wrong on this thread is reported on the render thread by Apply; nothing may be thrown into the void of a task.
                scope.Dispose();
                failure = e.Message;
            }

            lock (_lock)
            {
                if (value is not null)
                {
                    _ready?.Scope.Dispose(); // an earlier build that was never applied
                    _ready = (value, scope);
                    _failed = false;
                    _failure = null;
                }
                else
                {
                    _failed = true;
                    _failure = failure;
                }

                if (!_again)
                {
                    _running = false;
                    return;
                }

                _again = false;
            }
        }
    }
}

/// <summary>A renderer's group of pipelines that a shader change rebuilds: what a frame applies before it records anything, and what tests wait for.</summary>
internal interface IPipelineGroup : IDisposable
{
    /// <summary>Makes the pipelines rebuilt since the last frame current (on the render thread, at the start of a frame).</summary>
    void Apply(Frame frame);

    /// <summary>Waits until the builds in progress are done (tests).</summary>
    void WaitForPending();
}

/// <summary>
/// Pipelines made the first time a frame asks for them (<see cref="TryEnsure"/>), so that a feature that is off costs nothing: they compile on the calling thread that one time (the shader cache keeps the code for
/// the next run, and an import ahead of time has it already), then rebuild like any <see cref="ReloadablePipelines{T}"/>. When they do not build (a shader that does not compile) the error is logged once, they are
/// not tried again, and the frame does without the feature.
/// </summary>
/// <param name="failure">What the log says when they do not build: what is missing, and what the frame uses instead.</param>
internal sealed class OnDemandPipelines<T>(string failure) : IPipelineGroup
    where T : class
{
    private ReloadablePipelines<T>? _pipelines;
    private bool _failed;

    /// <summary>Whether they were made.</summary>
    public bool IsMade => _pipelines is not null;

    /// <summary>What to render with now: only after <see cref="TryEnsure"/> said they can be used.</summary>
    public T Current => _pipelines!.Current;

    /// <summary>Makes them with <paramref name="make"/> the first time, and says whether they can be used.</summary>
    public bool TryEnsure(Func<ReloadablePipelines<T>> make)
    {
        if (_pipelines is not null)
        {
            return true;
        }

        if (_failed)
        {
            return false;
        }

        try
        {
            _pipelines = make();
            return true;
        }
        catch (Exception e) when (e is ShaderCompileException or InvalidOperationException)
        {
            _failed = true;
            Log.Error("Rendering", $"{failure}: {e.Message}");
            return false;
        }
    }

    public void Apply(Frame frame) => _pipelines?.Apply(frame);

    public void WaitForPending() => _pipelines?.WaitForPending();

    public void Dispose() => _pipelines?.Dispose();
}
