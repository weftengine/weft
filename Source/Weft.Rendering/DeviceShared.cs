using System;
using System.Collections.Generic;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>
/// A renderer's hold on an object its device has one of (the <see cref="GeometryPool"/>, the <see cref="TextureStreamer"/>), shared by all the device's renderers: a model made by one can be drawn by another, as the
/// editor's viewports and thumbnails do. The object is made by the first <see cref="Acquire"/> and disposed with the last lease.
/// </summary>
internal sealed class DeviceShared<T> : IDisposable
    where T : class, IDisposable
{
    private static readonly Dictionary<GraphicsDevice, (T Value, int Leases)> s_shared = [];

    private readonly GraphicsDevice _device;
    private T? _value;

    private DeviceShared(GraphicsDevice device, T value)
    {
        _device = device;
        _value = value;
    }

    /// <summary>The device's object.</summary>
    public T Value => _value ?? throw new ObjectDisposedException(typeof(T).Name);

    /// <summary>Takes the device's object, making it with <paramref name="create"/> when no renderer has yet.</summary>
    public static DeviceShared<T> Acquire(GraphicsDevice device, Func<GraphicsDevice, T> create)
    {
        lock (s_shared)
        {
            (T value, int leases) = s_shared.TryGetValue(device, out var existing) ? existing : (create(device), 0);
            s_shared[device] = (value, leases + 1);
            return new DeviceShared<T>(device, value);
        }
    }

    public void Dispose()
    {
        lock (s_shared)
        {
            T? value = _value;
            if (value is null)
            {
                return;
            }

            _value = null;
            (_, int leases) = s_shared[_device];
            if (leases > 1)
            {
                s_shared[_device] = (value, leases - 1);
                return;
            }

            s_shared.Remove(_device);
            value.Dispose();
        }
    }
}
