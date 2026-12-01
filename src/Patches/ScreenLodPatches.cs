// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System.Threading;
using Assets.Scripts;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Electrical;
using Assets.Scripts.Objects.Items;
using Assets.Scripts.Serialization;
using Cysharp.Threading.Tasks;
using HarmonyLib;

namespace ScreenLod.Patches;

/// <summary>
/// Replaces vanilla <see cref="Computer"/>'s 500 ms 10 m culling loop with
/// <see cref="ScreenLodManager"/>'s multi-LOD live and snapshot-proxy pipeline across
/// Computers, Consoles, Laptops, and Tablets, and hooks aim-gated UI raycasting and
/// vanilla graphics preset changes.
/// </summary>
internal static class ScreenLodPatches {
	/// <summary>
	/// Suppresses vanilla <see cref="Computer"/>'s 10 m polling loop and registers the computer with <see cref="ScreenLodManager"/>.
	/// </summary>
	[HarmonyPatch(typeof(Computer), "CheckPlayerWithinViewableRange")]
	private static class SuppressVanillaViewBoundsLoopPatch {
		[HarmonyPrefix]
		private static bool Prefix(Computer __instance, CancellationToken cancellationToken, ref UniTaskVoid __result) {
			if (GameManager.IsBatchMode) {
				return true;
			}
			ScreenLodManager.Register(__instance);
			__result = default;
			return false;
		}
	}

	/// <summary>
	/// Registers a <see cref="Computer"/> when it enters render range.
	/// </summary>
	[HarmonyPatch(typeof(Computer), nameof(Computer.OnStartRender))]
	private static class ComputerStartRenderPatch {
		[HarmonyPostfix]
		private static void Postfix(Computer __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.Register(__instance);
			}
		}
	}

	/// <summary>
	/// Unregisters a <see cref="Computer"/> when it stops rendering.
	/// </summary>
	[HarmonyPatch(typeof(Computer), nameof(Computer.OnStopRender))]
	private static class ComputerStopRenderPatch {
		[HarmonyPostfix]
		private static void Postfix(Computer __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.Unregister(__instance);
			}
		}
	}

	/// <summary>
	/// Unregisters a <see cref="Computer"/> when destroyed.
	/// </summary>
	[HarmonyPatch(typeof(Computer), nameof(Computer.OnDestroy))]
	private static class ComputerDestroyPatch {
		[HarmonyPostfix]
		private static void Postfix(Computer __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.Unregister(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Computer"/> screen dirty when its interactable state changes.
	/// </summary>
	[HarmonyPatch(typeof(Computer), nameof(Computer.OnInteractableUpdated))]
	private static class ComputerInteractableUpdatedPatch {
		[HarmonyPostfix]
		private static void Postfix(Computer __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Computer"/> screen dirty when a motherboard or disc is inserted.
	/// </summary>
	[HarmonyPatch(typeof(Computer), nameof(Computer.OnChildEnterInventory))]
	private static class ComputerChildEnterPatch {
		[HarmonyPostfix]
		private static void Postfix(Computer __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Computer"/> screen dirty when a motherboard or disc is removed.
	/// </summary>
	[HarmonyPatch(typeof(Computer), nameof(Computer.OnChildExitInventory))]
	private static class ComputerChildExitPatch {
		[HarmonyPostfix]
		private static void Postfix(Computer __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Registers a <see cref="Laptop"/> when it enters render range.
	/// </summary>
	[HarmonyPatch(typeof(Laptop), nameof(Laptop.OnStartRender))]
	private static class LaptopStartRenderPatch {
		[HarmonyPostfix]
		private static void Postfix(Laptop __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.Register(__instance);
			}
		}
	}

	/// <summary>
	/// Unregisters a <see cref="Laptop"/> when it stops rendering.
	/// </summary>
	[HarmonyPatch(typeof(Laptop), nameof(Laptop.OnStopRender))]
	private static class LaptopStopRenderPatch {
		[HarmonyPostfix]
		private static void Postfix(Laptop __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.Unregister(__instance);
			}
		}
	}

	/// <summary>
	/// Unregisters a <see cref="Laptop"/> when destroyed via its <see cref="PowerTool"/> base class.
	/// </summary>
	[HarmonyPatch(typeof(PowerTool), nameof(PowerTool.OnDestroy))]
	private static class LaptopDestroyPatch {
		[HarmonyPostfix]
		private static void Postfix(PowerTool __instance) {
			if (!GameManager.IsBatchMode && __instance is Laptop laptop) {
				ScreenLodManager.Unregister(laptop);
			}
		}
	}

	/// <summary>
	/// Enforces aim-gated <c>_graphicRaycaster</c> state after vanilla <see cref="Laptop.Update100MS"/> runs.
	/// </summary>
	[HarmonyPatch(typeof(Laptop), nameof(Laptop.Update100MS))]
	private static class LaptopUpdate100MsPatch {
		[HarmonyPostfix]
		private static void Postfix(Laptop __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.SyncRaycaster(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Laptop"/> screen dirty when stowed or equipped in a slot.
	/// </summary>
	[HarmonyPatch(typeof(Laptop), nameof(Laptop.OnEnterInventory))]
	private static class LaptopEnterInventoryPatch {
		[HarmonyPostfix]
		private static void Postfix(Laptop __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Laptop"/> screen dirty when its interactable state changes.
	/// </summary>
	[HarmonyPatch(typeof(Laptop), nameof(Laptop.OnInteractableUpdated))]
	private static class LaptopInteractableUpdatedPatch {
		[HarmonyPostfix]
		private static void Postfix(Laptop __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Laptop"/> screen dirty after network interaction synchronisation.
	/// </summary>
	[HarmonyPatch(typeof(Laptop), nameof(Laptop.OnFinishedInteractionSync))]
	private static class LaptopFinishedInteractionSyncPatch {
		[HarmonyPostfix]
		private static void Postfix(Laptop __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Laptop"/> screen dirty when a motherboard, chip, or battery is inserted.
	/// </summary>
	[HarmonyPatch(typeof(Laptop), nameof(Laptop.OnChildEnterInventory))]
	private static class LaptopChildEnterPatch {
		[HarmonyPostfix]
		private static void Postfix(Laptop __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Laptop"/> screen dirty when a motherboard, chip, or battery is removed.
	/// </summary>
	[HarmonyPatch(typeof(Laptop), nameof(Laptop.OnChildExitInventory))]
	private static class LaptopChildExitPatch {
		[HarmonyPostfix]
		private static void Postfix(Laptop __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Registers a <see cref="Tablet"/> when it enters render range.
	/// </summary>
	[HarmonyPatch(typeof(Tablet), nameof(Tablet.OnStartRender))]
	private static class TabletStartRenderPatch {
		[HarmonyPostfix]
		private static void Postfix(Tablet __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.Register(__instance);
			}
		}
	}

	/// <summary>
	/// Unregisters a <see cref="Tablet"/> when it stops rendering.
	/// </summary>
	[HarmonyPatch(typeof(Tablet), nameof(Tablet.OnStopRender))]
	private static class TabletStopRenderPatch {
		[HarmonyPostfix]
		private static void Postfix(Tablet __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.Unregister(__instance);
			}
		}
	}

	/// <summary>
	/// Unregisters a <see cref="Tablet"/> when destroyed.
	/// </summary>
	[HarmonyPatch(typeof(Tablet), nameof(Tablet.OnDestroy))]
	private static class TabletDestroyPatch {
		[HarmonyPostfix]
		private static void Postfix(Tablet __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.Unregister(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Tablet"/> screen dirty when its interactable state changes.
	/// </summary>
	[HarmonyPatch(typeof(Tablet), nameof(Tablet.OnInteractableUpdated))]
	private static class TabletInteractableUpdatedPatch {
		[HarmonyPostfix]
		private static void Postfix(Tablet __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Tablet"/> screen dirty when moved into an inventory or hand slot.
	/// </summary>
	[HarmonyPatch(typeof(Tablet), nameof(Tablet.OnEnterInventory))]
	private static class TabletEnterInventoryPatch {
		[HarmonyPostfix]
		private static void Postfix(Tablet __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Tablet"/> screen dirty when its parent container or locality changes.
	/// </summary>
	[HarmonyPatch(typeof(Tablet), nameof(Tablet.OnParentLocalityChange))]
	private static class TabletParentLocalityPatch {
		[HarmonyPostfix]
		private static void Postfix(Tablet __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Tablet"/> screen dirty when slot visibility toggles.
	/// </summary>
	[HarmonyPatch(typeof(Tablet), nameof(Tablet.SetVisibility))]
	private static class TabletSetVisibilityPatch {
		[HarmonyPostfix]
		private static void Postfix(Tablet __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Tablet"/> screen dirty when a cartridge or battery is inserted.
	/// </summary>
	[HarmonyPatch(typeof(Tablet), nameof(Tablet.OnChildEnterInventory))]
	private static class TabletChildEnterPatch {
		[HarmonyPostfix]
		private static void Postfix(Tablet __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Tablet"/> screen dirty when a cartridge or battery is removed.
	/// </summary>
	[HarmonyPatch(typeof(Tablet), nameof(Tablet.OnChildExitInventory))]
	private static class TabletChildExitPatch {
		[HarmonyPostfix]
		private static void Postfix(Tablet __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Synchronously updates aim-gated <c>GraphicRaycaster</c> state right after <see cref="CursorManager.SetCursorTarget"/>
	/// and immediately before <c>InputModule.UpdateModule()</c> runs in <see cref="CursorManager.ManagerUpdate"/>.
	/// </summary>
	[HarmonyPatch(typeof(CursorManager), nameof(CursorManager.SetCursorTarget))]
	private static class CursorTargetRaycasterGatePatch {
		[HarmonyPostfix]
		private static void Postfix(CursorManager __instance) {
			if (!GameManager.IsBatchMode && __instance != null) {
				ScreenLodManager.OnCursorTargetUpdated(__instance.FoundThing);
			}
		}
	}

	/// <summary>
	/// Refreshes effective LOD budgets and distances after Stationeers loads user settings.
	/// </summary>
	[HarmonyPatch(typeof(Settings), nameof(Settings.LoadSettings))]
	private static class SettingsLoadPatch {
		[HarmonyPostfix]
		private static void Postfix() {
			ScreenLodConfig.RefreshFromVanillaSettings();
		}
	}

	/// <summary>
	/// Refreshes effective LOD budgets and distances after video settings are applied.
	/// </summary>
	[HarmonyPatch(typeof(Settings), nameof(Settings.ApplyVideoSettings))]
	private static class SettingsApplyVideoPatch {
		[HarmonyPostfix]
		private static void Postfix() {
			ScreenLodConfig.RefreshFromVanillaSettings();
		}
	}

	/// <summary>
	/// Refreshes effective LOD budgets and distances when the overall graphics quality preset changes.
	/// </summary>
	[HarmonyPatch(typeof(Settings), nameof(Settings.OnUpdateOverall))]
	private static class SettingsUpdateOverallPatch {
		[HarmonyPostfix]
		private static void Postfix() {
			ScreenLodConfig.RefreshFromVanillaSettings();
		}
	}

	/// <summary>
	/// Refreshes effective LOD budgets, distances, or proxy resolutions when individual graphics dropdowns change.
	/// </summary>
	[HarmonyPatch(typeof(Settings), nameof(Settings.OnValueChanged))]
	private static class SettingsValueChangedPatch {
		[HarmonyPostfix]
		private static void Postfix(SettingType settingType) {
			if (settingType == SettingType.OverallQuality
				|| settingType == SettingType.RenderDistance
				|| settingType == SettingType.TextureQuality) {
				ScreenLodConfig.RefreshFromVanillaSettings();
			}
		}
	}

	/// <summary>
	/// Clears tracked screens and releases proxy render textures on world unload.
	/// </summary>
	[HarmonyPatch(typeof(WorldManager), nameof(WorldManager.ClearWorld))]
	private static class ClearWorldPatch {
		[HarmonyPostfix]
		private static void Postfix() {
			ScreenLodPlugin.Lifecycle.RunClearWorld(ex => ScreenLodPlugin.Log?.LogError($"Error during ClearWorld: {ex}"));
		}
	}

	/// <summary>
	/// Clears tracked screens and releases proxy render textures on prefab reload.
	/// </summary>
	[HarmonyPatch(typeof(Prefab), nameof(Prefab.Clear))]
	private static class PrefabClearPatch {
		[HarmonyPostfix]
		private static void Postfix() {
			ScreenLodPlugin.Lifecycle.RunClearPrefabs(ex => ScreenLodPlugin.Log?.LogError($"Error during Prefab.Clear: {ex}"));
		}
	}
}
