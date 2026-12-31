using System.Windows;
using System.Windows.Media;

namespace TouchCenter.Services;

internal sealed class LauncherVm
{
    public LauncherItem Model { get; }
    public string Name => Loc.T(Model.Name);
    public string Glyph { get; }
    public ImageSource? Icon { get; }
    public Visibility IconVisibility => Icon != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GlyphVisibility => Icon == null ? Visibility.Visible : Visibility.Collapsed;

    public LauncherVm(LauncherItem model)
    {
        Model = model;
        Icon = IconLoader.LoadIcon(model.Target);
        Glyph = string.IsNullOrWhiteSpace(model.Glyph) ? "\uE7F4" : model.Glyph;
    }
}
