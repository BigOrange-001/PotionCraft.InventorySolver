namespace PotionCraftInventorySolver.Core.Presentation;

public static class VisibilityPolicy
{
    public static bool ShowPanel(bool loaded, bool unloading, bool loading, bool mainMenu) =>
        loaded && !unloading && !loading && !mainMenu;
    public static bool IsPanelRoom(string roomName) => roomName == "Laboratory" || roomName == "Meeting";
    public static bool ShowPanelInRoom(bool loaded, bool unloading, bool loading, bool mainMenu, bool allowedRoom, bool roomActive) =>
        ShowPanel(loaded, unloading, loading, mainMenu) && allowedRoom && roomActive;
    public static bool KeepWhileUnfocused(bool runtimeActive, bool focused, bool inputReady) =>
        runtimeActive && !focused && !inputReady;
    public static bool Show(bool loaded, bool unloading, bool loading, bool menuOff, bool laboratory, bool roomActive) =>
        loaded && !unloading && !loading && menuOff && laboratory && roomActive;
}
