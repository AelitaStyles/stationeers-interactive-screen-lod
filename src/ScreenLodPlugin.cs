// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Stationeers.ModKit;
using StationeersMods.Interface;

namespace ScreenLod;

/// <summary>
/// BepInEx and StationeersLaunchPad entry point for Screen LOD.
/// </summary>
[StationeersMod(PluginGuid, PluginName, PluginVersion)]
[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public sealed class ScreenLodPlugin : BaseUnityPlugin {
	/// <summary>BepInEx and StationeersLaunchPad plugin GUID.</summary>
	public const string PluginGuid = ThisAssembly.ModInfo.AssemblyGuid;
	/// <summary>Display name and assembly name for the mod.</summary>
	public const string PluginName = ThisAssembly.ModInfo.AssemblyName;
	/// <summary>Four-part numeric version generated from git tags.</summary>
	public const string PluginVersion = ThisAssembly.ModInfo.Version;
	/// <summary>Full <c>git describe</c> version string embedded at build time.</summary>
	public const string PluginVersionGit = ThisAssembly.ModInfo.VersionGit;
	/// <summary>ISO-8601 build timestamp converted to local time.</summary>
	public static readonly string PluginBuildTime = ThingLifetime.FormatLocalBuildTime(ThisAssembly.ModInfo.BuiltTime);

	/// <summary>BepInEx log source bound during <see cref="Awake"/>.</summary>
	internal static ManualLogSource Log { get; private set; }
	/// <summary>Active Harmony instance owning Screen LOD's patches.</summary>
	internal static Harmony HarmonyInstance { get; private set; }
	/// <summary>Shared lifecycle registry for world, prefab, and shutdown teardown callbacks.</summary>
	internal static ModLifecycle Lifecycle { get; } = new();

	/// <summary>
	/// Initialises logging and applies Screen LOD Harmony patches when the plugin loads.
	/// </summary>
	private void Awake() {
		Log = Logger;

		try {
			Log.LogInfo(
				$"Awake (Guid: {PluginGuid}, Version: {PluginVersionGit}, BuildTime: {PluginBuildTime})"
			);

			ScreenLodConfig.Initialize(Config);
			Lifecycle.Clear();
			Lifecycle.OnClearWorld(ScreenLodManager.ClearSessionState);
			Lifecycle.OnClearPrefabs(ScreenLodManager.ClearSessionState);
			Lifecycle.OnShutdown(ScreenLodManager.ClearSessionState);
			Lifecycle.OnShutdown(ScreenLodConfig.Dispose);
			HarmonyInstance = new Harmony(PluginGuid);
			HarmonyInstance.PatchAll();
			Lifecycle.Patch(HarmonyInstance, ex => Log?.LogError($"Error during lifecycle callback: {ex}"));
		} catch (Exception ex) {
			Log.LogError($"Error during Awake: {ex}");
		}
	}

	/// <summary>
	/// Releases active LOD proxies and removes Harmony patches when the plugin unloads.
	/// </summary>
	private void OnDestroy() {
		Logger.LogInfo($"OnDestroy (Version: {PluginVersionGit})");
		Lifecycle.RunShutdown(ex => Logger.LogError($"Error during shutdown: {ex}"));
		Lifecycle.Clear();
		HarmonyInstance?.UnpatchSelf();
		HarmonyInstance = null;
	}
}
