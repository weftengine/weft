using System;
using System.Collections.Generic;
using Weft.Native.RmlUi;

namespace Weft.UI;

internal sealed class UiElementTable
{
    private const int MinElementSweepCount = 256;

    private readonly Dictionary<ulong, WeakReference<UiElement>> _elements = [];
    private readonly List<ulong> _deadElements = [];
    private int _elementSweepThreshold = MinElementSweepCount;
    private bool _elementsDirty;

    public void MarkDirty() => _elementsDirty = true;

    public UiElement? Wrap(UiSystem ui, ulong handle, bool disposed)
    {
        if (handle == 0 || disposed)
        {
            return null;
        }

        ulong identity = Rml.ElementIdentity(handle);
        if (identity == 0)
        {
            Rml.ElementRelease(handle);
            return null;
        }

        if (_elements.TryGetValue(identity, out WeakReference<UiElement>? weak)
            && weak.TryGetTarget(out UiElement? existing)
            && !existing.IsDestroyed
            && Rml.ElementIdentity(existing.Native) == identity)
        {
            Rml.ElementRelease(handle);
            return existing;
        }

        return Register(new UiElement(ui, handle, identity: identity));
    }

    public UiElement Register(UiElement element)
    {
        if (element.Identity != 0)
        {
            if (_elements.Count >= _elementSweepThreshold)
            {
                Sweep();
            }

            _elements[element.Identity] = new WeakReference<UiElement>(element);
        }

        return element;
    }

    public void Reindex(UiElement element, ulong oldIdentity)
    {
        if (oldIdentity != element.Identity
            && oldIdentity != 0
            && _elements.TryGetValue(oldIdentity, out WeakReference<UiElement>? weak)
            && weak.TryGetTarget(out UiElement? current)
            && ReferenceEquals(current, element))
        {
            _elements.Remove(oldIdentity);
        }

        if (element.Identity != 0)
        {
            _elements[element.Identity] = new WeakReference<UiElement>(element);
        }
    }

    public void InvalidateAll()
    {
        if (!_elementsDirty)
        {
            return;
        }

        _elementsDirty = false;
        _deadElements.Clear();
        foreach ((ulong identity, WeakReference<UiElement> weak) in _elements)
        {
            if (!weak.TryGetTarget(out UiElement? element))
            {
                _deadElements.Add(identity);
                continue;
            }

            if (!element.IsDestroyed && !Rml.ElementIsAlive(element.Native))
            {
                element.Destroy();
                _deadElements.Add(identity);
            }
        }

        foreach (ulong dead in _deadElements)
        {
            _elements.Remove(dead);
        }

        _deadElements.Clear();
    }

    public void Clear()
    {
        _elements.Clear();
        _deadElements.Clear();
        _elementSweepThreshold = MinElementSweepCount;
        _elementsDirty = false;
    }

    private void Sweep()
    {
        _deadElements.Clear();
        foreach ((ulong identity, WeakReference<UiElement> weak) in _elements)
        {
            if (!weak.TryGetTarget(out UiElement? element) || element.IsDestroyed)
            {
                _deadElements.Add(identity);
            }
        }

        foreach (ulong dead in _deadElements)
        {
            _elements.Remove(dead);
        }

        _deadElements.Clear();
        _elementSweepThreshold = Math.Max(MinElementSweepCount, _elements.Count * 2);
    }
}
