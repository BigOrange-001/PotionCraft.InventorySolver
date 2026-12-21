using PotionCraft.ManagersSystem;
using PotionCraft.ManagersSystem.Menu;
using PotionCraft.ObjectBased;
using PotionCraft.SceneLoader;
using PotionCraftInventorySolver.Core.Presentation;
using PotionCraftInventorySolver.GameAccess;
using PotionCraft.Settings;
using System.Runtime.CompilerServices;

namespace PotionCraftInventorySolver.Snapshotting;

internal static class GameUiState
{
    public static bool InLoadedGame
    {
        get
        {
            if (!RuntimeReadiness.InputReady) return false;
            return ReadLoadedGame();
        }
    }
    // Keep native types out of the pre-input branch, including Mono's eager resolution.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReadLoadedGame()
    {
        try
        {
            return VisibilityPolicy.ShowPanel(ObjectsLoader.isLoaded, GameUnloader.IsUnloadingStarted(),
                Managers.SaveLoad == null || Managers.SaveLoad.IsNewGameStateLoadingNow,
                Managers.Menu == null || Managers.Menu.CurrentMenu == MenuManager.MenuScreen.Main ||
                Managers.Menu.breadcrumbs.Contains(MenuManager.MenuScreen.Main)) && SettingsInitializer.AllSettingsInitialized &&
                Managers.Game != null && Managers.Input != null && Managers.Cursor != null && Managers.Room != null &&
                Managers.Player != null && Managers.Potion != null && Managers.Ingredient != null && Managers.RecipeMap != null &&
                Managers.Menu != null && Managers.SaveLoad != null;
        }
        catch { return false; }
    }
    public static bool InAlchemy
    {
        get
        {
            if (!InLoadedGame) return false;
            return ReadAlchemy();
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReadAlchemy()
    {
        try { return Managers.RecipeMap != null && Managers.RecipeMap.recipeMapObject != null && Managers.RecipeMap.indicator != null &&
            Managers.Room != null && Managers.Room.CurrentRoom != null &&
            VisibilityPolicy.Show(true, false, false, Managers.Menu.CurrentMenu == MenuManager.MenuScreen.Off,
                Managers.Room.CurrentRoomIndex == RoomIndex.Laboratory, Managers.Room.CurrentRoom.gameObject.activeInHierarchy); }
        catch { return false; }
    }
    public static bool ShowPanelInCurrentRoom
    {
        get
        {
            if (!InLoadedGame) return false;
            return ReadPanelRoomVisible();
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReadPanelRoomVisible()
    {
        try
        {
            if (Managers.Room == null || Managers.Room.CurrentRoom == null || Managers.Menu == null) return false;
            var room = Managers.Room.CurrentRoomIndex;
            var allowed = room == RoomIndex.Laboratory || room == RoomIndex.Meeting;
            var mainMenu = Managers.Menu.CurrentMenu == MenuManager.MenuScreen.Main ||
                Managers.Menu.breadcrumbs.Contains(MenuManager.MenuScreen.Main);
            return VisibilityPolicy.ShowPanelInRoom(true, false, false, mainMenu, allowed,
                Managers.Room.CurrentRoom.gameObject.activeInHierarchy);
        }
        catch { return false; }
    }
}
