using System;
using System.Reflection;
using PotionCraft.ManagersSystem.Npc;
using PotionCraft.ManagersSystem.RecipeMap;
using PotionCraft.Npc.MonoBehaviourScripts;
using PotionCraft.ObjectBased.RecipeMap.RecipeMapItem.IndicatorMapItem;

namespace PotionCraftInventorySolver.GameAccess;

internal sealed class InterfaceBindings
{
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly PropertyInfo _currentNpc;
    private readonly FieldInfo _health;
    private readonly MethodInfo _currentTier;

    public InterfaceBindings()
    {
        _currentNpc = typeof(NpcManager).GetProperty("CurrentNpcMonoBehaviour", InstanceMembers)
            ?? throw new MissingMemberException(typeof(NpcManager).FullName, "CurrentNpcMonoBehaviour");
        _health = typeof(IndicatorMapItem).GetField("health", InstanceMembers)
            ?? throw new MissingFieldException(typeof(IndicatorMapItem).FullName, "health");
        _currentTier = typeof(RecipeMapManager).GetMethod("GetEffectTier", InstanceMembers, null, Type.EmptyTypes, null)
            ?? throw new MissingMethodException(typeof(RecipeMapManager).FullName, "GetEffectTier()");
        if (_currentNpc.PropertyType != typeof(NpcMonoBehaviour) || _currentNpc.GetGetMethod(true) == null ||
            _health.FieldType != typeof(float) || _currentTier.ReturnType != typeof(int))
            throw new NotSupportedException("Potion Craft interface signatures differ from the researched build.");
    }

    public NpcMonoBehaviour? CurrentNpc(NpcManager manager) => (NpcMonoBehaviour?)_currentNpc.GetValue(manager);
    public float Health(IndicatorMapItem indicator) => (float)_health.GetValue(indicator);
    // Only reads the real, already-overlapping target. Never move a bottle to probe a candidate.
    public int CurrentTier(RecipeMapManager manager) => (int)_currentTier.Invoke(manager, null);
}
