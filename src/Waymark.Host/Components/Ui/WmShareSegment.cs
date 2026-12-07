namespace Waymark.Host.Components.Ui;

/// <summary>
/// One slice of a <see cref="WmShareBar{TKey}"/>: what it is, its value as text, where it starts and how wide it is in percent of the whole bar, and the
/// class that colours it (a family class such as the tool families' sets --wm-group).
/// </summary>
public sealed record WmShareSegment<TKey>(TKey Key, string Label, string ValueText, double Start, double Width, string CssClass);
