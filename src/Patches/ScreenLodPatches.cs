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
		/// <summary>Registers the computer and skips vanilla's 500 ms view-bounds loop on clients.</summary>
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
		/// <summary>Registers the computer with <see cref="ScreenLodManager"/>.</summary>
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
		/// <summary>Unregisters the computer from <see cref="ScreenLodManager"/>.</summary>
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
		/// <summary>Unregisters the destroyed computer from <see cref="ScreenLodManager"/>.</summary>
		[HarmonyPostfix]
		private static void Postfix(Computer __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.Unregister(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Computer"/> screen dirty when its interactable state (including power and on/off) changes.
	/// </summary>
	[HarmonyPatch(typeof(Computer), nameof(Computer.OnInteractableUpdated))]
	private static class ComputerInteractableUpdatedPatch {
		/// <summary>Notifies <see cref="ScreenLodManager"/> that the computer's screen state changed.</summary>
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
		/// <summary>Notifies <see cref="ScreenLodManager"/> after a motherboard or disc is inserted.</summary>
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
		/// <summary>Notifies <see cref="ScreenLodManager"/> after a motherboard or disc is removed.</summary>
		[HarmonyPostfix]
		private static void Postfix(Computer __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Console"/> screen dirty when its build state changes (such as installing or removing glass).
	/// </summary>
	[HarmonyPatch(typeof(Console), nameof(Console.UpdateStateVisualizer))]
	private static class ConsoleUpdateStateVisualizerPatch {
		/// <summary>Notifies <see cref="ScreenLodManager"/> when console build state changes.</summary>
		[HarmonyPostfix]
		private static void Postfix(Console __instance) {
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
		/// <summary>Registers the laptop with <see cref="ScreenLodManager"/>.</summary>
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
		/// <summary>Unregisters the laptop from <see cref="ScreenLodManager"/>.</summary>
		[HarmonyPostfix]
		private static void Postfix(Laptop __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.Unregister(__instance);
			}
		}
	}

	/// <summary>
	/// Unregisters a <see cref="Laptop"/> or <see cref="Tablet"/> when destroyed via their <see cref="PowerTool"/> base class.
	/// </summary>
	[HarmonyPatch(typeof(PowerTool), nameof(PowerTool.OnDestroy))]
	private static class PowerToolDestroyPatch {
		/// <summary>Unregisters destroyed laptops and tablets from <see cref="ScreenLodManager"/>.</summary>
		[HarmonyPostfix]
		private static void Postfix(PowerTool __instance) {
			if (!GameManager.IsBatchMode && (__instance is Laptop || __instance is Tablet)) {
				ScreenLodManager.Unregister(__instance);
			}
		}
	}

	/// <summary>
	/// Enforces aim-gated <c>_graphicRaycaster</c> state after vanilla <see cref="Laptop.Update100MS"/> runs.
	/// </summary>
	[HarmonyPatch(typeof(Laptop), nameof(Laptop.Update100MS))]
	private static class LaptopUpdate100MsPatch {
		/// <summary>Re-applies aim-gated raycaster state after vanilla's periodic raycaster toggle.</summary>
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
		/// <summary>Notifies <see cref="ScreenLodManager"/> when the laptop enters an inventory slot.</summary>
		[HarmonyPostfix]
		private static void Postfix(Laptop __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.NotifyStateChanged(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Laptop"/> screen dirty when its interactable state (including power and on/off) changes.
	/// </summary>
	[HarmonyPatch(typeof(Laptop), nameof(Laptop.OnInteractableUpdated))]
	private static class LaptopInteractableUpdatedPatch {
		/// <summary>Notifies <see cref="ScreenLodManager"/> that the laptop's screen state changed.</summary>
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
		/// <summary>Notifies <see cref="ScreenLodManager"/> after multiplayer interaction sync completes.</summary>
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
		/// <summary>Notifies <see cref="ScreenLodManager"/> after a motherboard, chip, or battery is inserted.</summary>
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
		/// <summary>Notifies <see cref="ScreenLodManager"/> after a motherboard, chip, or battery is removed.</summary>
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
		/// <summary>Registers the tablet with <see cref="ScreenLodManager"/>.</summary>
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
		/// <summary>Unregisters the tablet from <see cref="ScreenLodManager"/>.</summary>
		[HarmonyPostfix]
		private static void Postfix(Tablet __instance) {
			if (!GameManager.IsBatchMode) {
				ScreenLodManager.Unregister(__instance);
			}
		}
	}

	/// <summary>
	/// Marks a <see cref="Tablet"/> screen dirty when its interactable state (including power and on/off) changes.
	/// </summary>
	[HarmonyPatch(typeof(Tablet), nameof(Tablet.OnInteractableUpdated))]
	private static class TabletInteractableUpdatedPatch {
		/// <summary>Notifies <see cref="ScreenLodManager"/> that the tablet's screen state changed.</summary>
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
		/// <summary>Notifies <see cref="ScreenLodManager"/> when the tablet enters an inventory or hand slot.</summary>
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
		/// <summary>Notifies <see cref="ScreenLodManager"/> when the tablet's parent container or locality changes.</summary>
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
		/// <summary>Notifies <see cref="ScreenLodManager"/> after vanilla slot visibility toggles.</summary>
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
		/// <summary>Notifies <see cref="ScreenLodManager"/> after a cartridge or battery is inserted.</summary>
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
		/// <summary>Notifies <see cref="ScreenLodManager"/> after a cartridge or battery is removed.</summary>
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
		/// <summary>Forwards the aimed <see cref="Thing"/> to <see cref="ScreenLodManager"/> for synchronous raycaster gating.</summary>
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
		/// <summary>Recomputes effective LOD settings from loaded vanilla presets.</summary>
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
		/// <summary>Recomputes effective LOD settings after video settings apply.</summary>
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
		/// <summary>Recomputes effective LOD settings after overall quality changes.</summary>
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
		/// <summary>Recomputes effective LOD settings when quality, render distance, or texture quality changes.</summary>
		[HarmonyPostfix]
		private static void Postfix(SettingType settingType) {
			if (settingType == SettingType.OverallQuality
				|| settingType == SettingType.RenderDistance
				|| settingType == SettingType.TextureQuality) {
				ScreenLodConfig.RefreshFromVanillaSettings();
			}
		}
	}
}
