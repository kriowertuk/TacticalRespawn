using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using TacticalRespawn.Patches;

namespace TacticalRespawn
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class Plugin : BasePlugin
    {
        public const string PluginGuid = "com.krio.tacticalrespawn";
        public const string PluginName = "TacticalRespawn";
        public const string PluginVersion = "1.2.0";

        internal static new ManualLogSource Log;
        internal static ConfigEntry<bool> EnableTacticalRespawn;
        internal static ConfigEntry<bool> TeleportToInitialSpawn;
        internal static ConfigEntry<bool> PreferTeammateOverInitialSpawn;
        internal static ConfigEntry<float> CriticalHpThreshold;
        internal static ConfigEntry<float> SpawnRegenPerSecond;
        internal static ConfigEntry<float> TeammateRegenPerSecond;

        private Harmony _harmony;

        public override void Load()
        {
            Log = base.Log;

            EnableTacticalRespawn = Config.Bind(
                "General",
                "Enable Tactical Respawn",
                true,
                "Перехватывает критический или летальный урон, запускает регенерацию и возвращает в бой."
            );

            TeleportToInitialSpawn = Config.Bind(
                "General",
                "Teleport To Initial Spawn",
                true,
                "Переносить персонажа при критическом ранении или смерти."
            );

            PreferTeammateOverInitialSpawn = Config.Bind(
                "General",
                "Prefer Teammate Over Initial Spawn",
                false,
                "Если включено — переносит к живому напарнику в Fika вместо места высадки."
            );

            CriticalHpThreshold = Config.Bind(
                "General",
                "Critical HP Threshold",
                5.0f,
                new ConfigDescription(
                    "Порог HP головы или груди, при падении ниже которого срабатывает экстренный перенос.",
                    new AcceptableValueRange<float>(1.0f, 35.0f)
                )
            );

            SpawnRegenPerSecond = Config.Bind(
                "Regeneration",
                "Spawn Regen Rate (HP/sec)",
                                              10.0f,
                                              new ConfigDescription(
                                                  "Скорость регенерации здоровья (HP в секунду) при переносе на точку высадки.",
                                                                    new AcceptableValueRange<float>(0.5f, 100.0f)
                                              )
            );

            TeammateRegenPerSecond = Config.Bind(
                "Regeneration",
                "Teammate Regen Rate (HP/sec)",
                                                 2.0f,
                                                 new ConfigDescription(
                                                     "Скорость регенерации здоровья (HP в секунду) при переносе к союзнику.",
                                                                       new AcceptableValueRange<float>(0.5f, 100.0f)
                                                 )
            );

            _harmony = new Harmony(PluginGuid);
            RespawnPatch.Apply(_harmony);

            Log.LogInfo($"{PluginName} v{PluginVersion} загружен.");
        }

        public override bool Unload()
        {
            _harmony?.UnpatchSelf();
            return base.Unload();
        }
    }
}
