using System;
using System.Collections.Concurrent;

namespace SurfaceJukebox.Services;

internal sealed class MainThreadDispatcher
{
    private readonly ConcurrentQueue<Action> _actions = new();
    private bool _enabled;

    public void Enable()
    {
        if (_enabled)
        {
            return;
        }

        _enabled = true;
        StaticUnityMethods.OnUpdate += OnUpdate;
    }

    public void Disable()
    {
        if (!_enabled)
        {
            return;
        }

        StaticUnityMethods.OnUpdate -= OnUpdate;
        _enabled = false;

        while (_actions.TryDequeue(out _))
        {
        }
    }

    public void Enqueue(Action action)
    {
        _actions.Enqueue(action);
    }

    private void OnUpdate()
    {
        while (_actions.TryDequeue(out Action action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                LabApi.Features.Console.Logger.Error($"[SurfaceJukebox] Main-thread action failed: {ex}");
            }
        }
    }
}
