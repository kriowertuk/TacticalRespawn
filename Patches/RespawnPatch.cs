using System;
using System.Linq;
using Comfort.Common;
using EFT;
using EFT.HealthSystem;
using HarmonyLib;
using UnityEngine;

namespace TacticalRespawn.Patches
{
    public static class RespawnPatch
    {
        private static bool _isReviving;
        private static float _lastRespawnTime;
        private static Vector3 _initialSpawnPosition;
        private static bool _hasInitialSpawn;

        private const float RespawnCooldown = 2.0f;

        public static void Apply(Harmony harmony)
        {
            var onGameStartedMethod = AccessTools.Method(typeof(GameWorld), nameof(GameWorld.OnGameStarted));
            if (onGameStartedMethod != null)
            {
                harmony.Patch(onGameStartedMethod, postfix: new HarmonyMethod(typeof(RespawnPatch), nameof(OnGameStartedPostfix)));
                Plugin.Log.LogInfo("Патч GameWorld.OnGameStarted установлен.");
            }
            else
            {
                Plugin.Log.LogWarning("Не удалось найти GameWorld.OnGameStarted!");
            }

            var changeHealthMethod = AccessTools.Method(typeof(ActiveHealthController), nameof(ActiveHealthController.ChangeHealth));
            if (changeHealthMethod != null)
            {
                harmony.Patch(changeHealthMethod, prefix: new HarmonyMethod(typeof(RespawnPatch), nameof(ChangeHealthPrefix)));
                Plugin.Log.LogInfo("Патч ActiveHealthController.ChangeHealth установлен.");
            }
            else
            {
                Plugin.Log.LogWarning("Не удалось найти ActiveHealthController.ChangeHealth!");
            }

            var killMethod = AccessTools.Method(typeof(ActiveHealthController), nameof(ActiveHealthController.Kill));
            if (killMethod != null)
            {
                harmony.Patch(killMethod, prefix: new HarmonyMethod(typeof(RespawnPatch), nameof(KillPrefix)));
                Plugin.Log.LogInfo("Патч ActiveHealthController.Kill установлен.");
            }
            else
            {
                Plugin.Log.LogWarning("Не удалось найти ActiveHealthController.Kill!");
            }
        }

        [HarmonyPostfix]
        private static void OnGameStartedPostfix(GameWorld __instance)
        {
            _hasInitialSpawn = false;
            _isReviving = false;
            _lastRespawnTime = 0f;

            if (__instance != null && __instance.MainPlayer != null)
            {
                SaveInitialSpawn(__instance.MainPlayer);
            }
        }

        private static void SaveInitialSpawn(Player localPlayer)
        {
            if (_hasInitialSpawn || localPlayer == null)
                return;

            _initialSpawnPosition = localPlayer.Position;
            _hasInitialSpawn = true;
            Plugin.Log.LogInfo($"Точка высадки сохранена: {_initialSpawnPosition}");
        }

        [HarmonyPrefix]
        private static void ChangeHealthPrefix(ActiveHealthController __instance, int bodyPart, ref float value)
        {
            if (!Plugin.EnableTacticalRespawn.Value || _isReviving)
                return;

            if (!IsLocalPlayerController(__instance, out var gameWorld, out var localPlayer))
                return;

            if (!_hasInitialSpawn)
            {
                SaveInitialSpawn(localPlayer);
            }

            // Реагируем только на получение урона (value < 0) по голове (0) или груди (1)
            if (value >= 0f || (bodyPart != 0 && bodyPart != 1))
                return;

            var getHealthMethod = AccessTools.Method(typeof(ActiveHealthController), nameof(ActiveHealthController.GetBodyPartHealth));
            if (getHealthMethod == null)
                return;

            var enumType = getHealthMethod.GetParameters()[0].ParameterType;
            var enumVal = Enum.ToObject(enumType, bodyPart);
            var healthStruct = getHealthMethod.Invoke(__instance, new object[] { enumVal, false });

            var currentProp = AccessTools.Property(healthStruct.GetType(), "Current");
            if (currentProp == null)
                return;

            float currentHp = (float)currentProp.GetValue(healthStruct);
            float predictedHp = currentHp + value;
            float threshold = Plugin.CriticalHpThreshold.Value;

            if (predictedHp <= threshold)
            {
                if (predictedHp <= 1.0f)
                {
                    value = -(currentHp - 1.0f);
                    if (value > 0f)
                        value = 0f;
                }

                TriggerTacticalRespawn(__instance, gameWorld, localPlayer);
            }
        }

        [HarmonyPrefix]
        private static bool KillPrefix(ActiveHealthController __instance)
        {
            if (!Plugin.EnableTacticalRespawn.Value || _isReviving)
                return true;

            if (!IsLocalPlayerController(__instance, out var gameWorld, out var localPlayer))
                return true;

            TriggerTacticalRespawn(__instance, gameWorld, localPlayer);
            return false;
        }

        private static bool IsLocalPlayerController(ActiveHealthController controller, out GameWorld gameWorld, out Player localPlayer)
        {
            gameWorld = Singleton<GameWorld>.Instance;
            localPlayer = gameWorld != null ? gameWorld.MainPlayer : null;

            return localPlayer != null && controller == localPlayer.ActiveHealthController;
        }

        private static void TriggerTacticalRespawn(ActiveHealthController healthController, GameWorld gameWorld, Player localPlayer)
        {
            _isReviving = true;
            try
            {
                healthController.RestoreFullHealth();
                healthController.ChangeEnergy(100f);
                healthController.ChangeHydration(100f);

                if (Plugin.TeleportToInitialSpawn.Value && Time.time - _lastRespawnTime > RespawnCooldown)
                {
                    _lastRespawnTime = Time.time;
                    TeleportToDeploymentSpot(gameWorld, localPlayer);
                }
            }
            finally
            {
                _isReviving = false;
            }
        }

        private static void TeleportToDeploymentSpot(GameWorld gameWorld, Player localPlayer)
        {
            if (Plugin.PreferTeammateOverInitialSpawn.Value)
            {
                var teammate = gameWorld.AllAlivePlayersList
                .FirstOrDefault(p => p != null && p != localPlayer && !p.IsAI && p.HealthController.IsAlive);

                if (teammate != null)
                {
                    Vector3 safePos = teammate.Position + Vector3.up * 0.2f - teammate.Transform.forward * 1.0f;
                    localPlayer.Teleport(safePos, false);
                    return;
                }
            }

            if (_hasInitialSpawn)
            {
                localPlayer.Teleport(_initialSpawnPosition + Vector3.up * 0.25f, false);
                Plugin.Log.LogInfo("Персонаж перенесён на место высадки.");
                return;
            }

            localPlayer.Teleport(localPlayer.Position + Vector3.up * 0.5f, false);
        }
    }
}
