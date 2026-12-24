using HarmonyLib;
using System.Reflection;

public class OcbClaimAutoRepair : IModApi
{
    public void InitMod(Mod mod)
    {
        Log.Out("[OcbClaimAutoRepair] Harmony patch: {0}", GetType());
        Harmony harmony = new Harmony(GetType().ToString());
        harmony.PatchAll(Assembly.GetExecutingAssembly());
    }
}
