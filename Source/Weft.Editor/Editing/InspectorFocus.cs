using System;

namespace Weft.Editor.Editing;

/// <summary>What the inspector shows.</summary>
public enum InspectorTarget
{
    /// <summary>The components of the selected entities.</summary>
    Entity,

    /// <summary>The selected asset of the asset browser: its import settings and a preview.</summary>
    Asset,
}

/// <summary>
/// Which selection the inspector follows: the one that changed last. Click an entity and the inspector shows its components; click a file in the asset browser and it shows that file's import settings; click
/// an entity again and it is back. A selection that is <em>cleared</em> does not take the inspector from the other one, except that clearing the asset selection hands it back to the entity (the asset it showed is gone).
/// No window: the tests drive it with a project.
/// </summary>
public sealed class InspectorFocus
{
    private readonly EditorProject _project;
    private Selection _selection;
    private bool _detached;

    /// <summary>Follows the entity selection and the asset browser's selection of <paramref name="project"/>.</summary>
    public InspectorFocus(EditorProject project)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _selection = _project.Selected;
        _selection.Changed += OnEntities;
        _project.StageChanged += OnStageChanged;
        _project.Browser.SelectionChanged += OnAssets;
    }

    /// <summary>What the inspector shows now.</summary>
    public InspectorTarget Target { get; private set; } = InspectorTarget.Entity;

    /// <summary>The asset the inspector shows when <see cref="Target"/> is <see cref="InspectorTarget.Asset"/> (the browser's active row), or null.</summary>
    public string? AssetPath => Target == InspectorTarget.Asset ? _project.Browser.Active : null;

    private void OnStageChanged()
    {
        _selection.Changed -= OnEntities;
        _selection = _project.Selected;
        _selection.Changed += OnEntities;
        Target = InspectorTarget.Entity;
    }

    private void OnEntities()
    {
        if (_project.Selected.Count > 0)
        {
            Target = InspectorTarget.Entity;
        }
    }

    private void OnAssets()
    {
        if (_project.Browser.Active is not null)
        {
            Target = InspectorTarget.Asset;
        }
        else if (Target == InspectorTarget.Asset)
        {
            Target = InspectorTarget.Entity;
        }
    }

    /// <summary>Stops following (the panel that made it is going away).</summary>
    public void Detach()
    {
        if (_detached)
        {
            return;
        }

        _detached = true;
        _selection.Changed -= OnEntities;
        _project.StageChanged -= OnStageChanged;
        _project.Browser.SelectionChanged -= OnAssets;
    }
}
