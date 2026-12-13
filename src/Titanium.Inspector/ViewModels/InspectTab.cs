namespace Titanium.Inspector.ViewModels;

/// <summary>
/// Inspect pane tabs. Values match <see cref="MainWindowViewModel.SelectedInspectTabIndex"/>.
/// Request and Response each show headers and body. Contextual tabs (Diff, WS, SSE, Protobuf, Auth)
/// stay in this order and are hidden when they do not apply. Statistics is always last.
/// </summary>
public enum InspectTab
{
    Request = 0,
    Response = 1,
    Diff = 2,
    WsFrames = 3,
    Sse = 4,
    Protobuf = 5,
    Auth = 6,
    Statistics = 7,
}
