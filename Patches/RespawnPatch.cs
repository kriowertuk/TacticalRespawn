using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Unity.IL2CPP.Utils.Collections;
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

        // Состояние активной регенерации
        private static float _activeRegenRate;
        private static bool _isRegenerating;

        // Кэш рефлексии для работы со здоровьем частей тела без зависимости от EBodyPart
        private static MethodInfo _getBodyPartHealthMethod;
        private static MethodInfo _changeHealthMethod;
        private static Type _bodyPartEnumType;
        private static PropertyInfo _currentHpProp;
        private static PropertyInfo _maximumHpProp;

        private const float RespawnCooldown = 2.0f;
        private const float RegenTickInterval = 0.25f;

        public static void Apply(Harmony harmony)
        {
            InitHealthReflection();

            var onGameStartedMethod = AccessTools.Method(typeof(GameWorld), nameof(GameWorld.OnGameStarted));
            if (onGameStartedMethod != null)
            {
                harmony.Patch(onGameStartedMethod, postfix: new HarmonyMethod(typeof(RespawnPatch), nameof(OnGameStartedPostfix)));
                Plugin.Log.LogInfo("Патч GameWorld.OnGameStarted установлен.");
            }

            if (_changeHealthMethod != null)
            {
                harmony.Patch(_changeHealthMethod, prefix: new HarmonyMethod(typeof(RespawnPatch), nameof(ChangeHealthPrefix)));
                Plugin.Log.LogInfo("Патч ActiveHealthController.ChangeHealth установлен.");
            }

            var killMethod = AccessTools.Method(typeof(ActiveHealthController), nameof(ActiveHealthController.Kill));
            if (killMethod != null)
            {
                harmony.Patch(killMethod, prefix: new HarmonyMethod(typeof(RespawnPatch), nameof(KillPrefix)));
                Plugin.Log.LogInfo("Патч ActiveHealthController.Kill установлен.");
            }
        }

        private static void InitHealthReflection()
        {
            _changeHealthMethod = AccessTools.Method(typeof(ActiveHealthController), nameof(ActiveHealthController.ChangeHealth));
            _getBodyPartHealthMethod = AccessTools.Method(typeof(ActiveHealthController), nameof(ActiveHealthController.GetBodyPartHealth));

            if (_getBodyPartHealthMethod != null)
            {
                _bodyPartEnumType = _getBodyPartHealthMethod.GetParameters()[0].ParameterType;
                var returnType = _getBodyPartHealthMethod.ReturnType;
                _currentHpProp = AccessTools.Property(returnType, "Current");
                _maximumHpProp = AccessTools.Property(returnType, "Maximum");
            }
        }

        [HarmonyPostfix]
        private static void OnGameStartedPostfix(GameWorld __instance)
        {
            _hasInitialSpawn = false;
            _isReviving = false;
            _isRegenerating = false;
            _activeRegenRate = 0f;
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

            if (!TryGetPartHp(__instance, bodyPart, out float currentHp, out _))
                return;

            float predictedHp = currentHp + value;
            float threshold = Plugin.CriticalHpThreshold.Value;

            if (predictedHp <= threshold)
            {
                // Не даём HP упасть ниже 1, чтобы не запустился экран смерти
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
                // Снимаем критические негативные эффекты (кровотечения, переломы, контузии) без мгновенного лечения на 100%
                healthController.RemoveNegativeEffects(default);

                // Если голова или грудь выбиты в 0 (например, при перехвате Kill), ставим безопасный минимум 5 HP
                EnsureVitalPartMinimum(healthController, 0, 5.0f);
                EnsureVitalPartMinimum(healthController, 1, 5.0f);

                bool teleportedToTeammate = false;

                if (Plugin.TeleportToInitialSpawn.Value && Time.time - _lastRespawnTime > RespawnCooldown)
                {
                    _lastRespawnTime = Time.time;
                    teleportedToTeammate = TeleportToDeploymentSpot(gameWorld, localPlayer);
                }

                // Устанавливаем скорость регенерации: 2 HP/сек к союзнику, 10 HP/сек на респаун
                float targetRate = teleportedToTeammate
                ? Plugin.TeammateRegenPerSecond.Value
                : Plugin.SpawnRegenPerSecond.Value;

                StartOrUpdateRegen(gameWorld, healthController, targetRate);
            }
            finally
            {
                _isReviving = false;
            }
        }

        private static void EnsureVitalPartMinimum(ActiveHealthController controller, int bodyPartIndex, float minHp)
        {
            if (TryGetPartHp(controller, bodyPartIndex, out float current, out float max))
            {
                float target = Math.Min(minHp, max);
                if (current < target)
                {
                    ApplyHealToPart(controller, bodyPartIndex, target - current);
                }
            }
        }

        private static void StartOrUpdateRegen(GameWorld gameWorld, ActiveHealthController controller, float ratePerSecond)
        {
            _activeRegenRate = ratePerSecond;
            Plugin.Log.LogInfo($"Запущена регенерация здоровья: {_activeRegenRate} HP/сек.");

            if (!_isRegenerating && gameWorld != null)
            {
                _isRegenerating = true;
                gameWorld.StartCoroutine(HealthRegenCoroutine(controller).WrapToIl2Cpp());
            }
        }

        private static IEnumerator HealthRegenCoroutine(ActiveHealthController controller)
        {
            // Индексы основных частей тела в EBodyPart: 0=Head, 1=Chest, 2=Stomach, 3=LeftArm, 4=RightArm, 5=LeftLeg, 6=RightLeg
            int[] bodyParts = { 0, 1, 2, 3, 4, 5, 6 };

            while (Singleton<GameWorld>.Instance != null && controller != null && controller.IsAlive)
            {
                yield return new WaitForSeconds(RegenTickInterval);

                if (_activeRegenRate <= 0f)
                    break;

                // Собираем список всех частей тела, у которых HP ниже максимума
                var damagedParts = new List<(int part, float missing)>();
                foreach (int part in bodyParts)
                {
                    if (TryGetPartHp(controller, part, out float current, out float max) && current < max - 0.01f)
                    {
                        damagedParts.Add((part, max - current));
                    }
                }

                // Если все части тела полностью восстановлены — завершаем корутину
                if (damagedParts.Count == 0)
                    break;

                float healPool = _activeRegenRate * RegenTickInterval;
                float healPerPart = healPool / damagedParts.Count;

                _isReviving = true;
                try
                {
                    foreach (var (part, missing) in damagedParts)
                    {
                        float healAmount = Math.Min(healPerPart, missing);
                        ApplyHealToPart(controller, part, healAmount);
                    }
                }
                finally
                {
                    _isReviving = false;
                }
            }

            _isRegenerating = false;
            _activeRegenRate = 0f;
            Plugin.Log.LogInfo("Регенерация здоровья завершена.");
        }

        private static bool TryGetPartHp(ActiveHealthController controller, int bodyPartIndex, out float current, out float maximum)
        {
            current = 0f;
            maximum = 0f;

            if (_getBodyPartHealthMethod == null || _bodyPartEnumType == null || _currentHpProp == null || _maximumHpProp == null)
                return false;

            var enumVal = Enum.ToObject(_bodyPartEnumType, bodyPartIndex);
            var healthStruct = _getBodyPartHealthMethod.Invoke(controller, new object[] { enumVal, false });
            if (healthStruct == null)
                return false;

            current = (float)_currentHpProp.GetValue(healthStruct);
            maximum = (float)_maximumHpProp.GetValue(healthStruct);
            return true;
        }

        private static void ApplyHealToPart(ActiveHealthController controller, int bodyPartIndex, float amount)
        {
            if (_changeHealthMethod == null || _bodyPartEnumType == null || amount <= 0f)
                return;

            var enumVal = Enum.ToObject(_bodyPartEnumType, bodyPartIndex);
            var parameters = _changeHealthMethod.GetParameters();
            var args = new object[parameters.Length];
            args[0] = enumVal;
            args[1] = amount;

            // Заполняем оставшиеся параметры (например, DamageInfoStruct) значениями по умолчанию
            for (int i = 2; i < parameters.Length; i++)
            {
                args[i] = parameters[i].ParameterType.IsValueType
                ? Activator.CreateInstance(parameters[i].ParameterType)
                : null;
            }

            _changeHealthMethod.Invoke(controller, args);
        }

        /// <summary>
        /// Возвращает true, если перенос выполнен к союзнику, и false — если на место высадки.
        /// </summary>
        private static bool TeleportToDeploymentSpot(GameWorld gameWorld, Player localPlayer)
        {
            if (Plugin.PreferTeammateOverInitialSpawn.Value)
            {
                var teammate = gameWorld.AllAlivePlayersList
                .FirstOrDefault(p => p != null && p != localPlayer && !p.IsAI && p.HealthController.IsAlive);

                if (teammate != null)
                {
                    Vector3 safePos = teammate.Position + Vector3.up * 0.2f - teammate.Transform.forward * 1.0f;
                    localPlayer.Teleport(safePos, false);
                    Plugin.Log.LogInfo("Персонаж перенесён к союзнику.");
                    return true;
                }
            }

            if (_hasInitialSpawn)
            {
                localPlayer.Teleport(_initialSpawnPosition + Vector3.up * 0.25f, false);
                Plugin.Log.LogInfo("Персонаж перенесён на место высадки.");
                return false;
            }

            localPlayer.Teleport(localPlayer.Position + Vector3.up * 0.5f, false);
            return false;
        }
    }
}
