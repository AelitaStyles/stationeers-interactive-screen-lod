// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using Assets.Scripts;
using Assets.Scripts.Serialization;
using BepInEx.Configuration;
using UnityEngine;

namespace ScreenLod;

/// <summary>
/// Binds BepInEx configuration entries and synchronises effective LOD budgets, distances, and
/// proxy resolutions with Stationeers' vanilla graphics settings presets.
/// </summary>
internal static class ScreenLodConfig {
	private static ConfigFile _configFile;
	private static ConfigEntry<bool> _enabled;
	private static ConfigEntry<bool> _followVanillaGraphics;
	private static ConfigEntry<float> _distanceScale;
	private static ConfigEntry<int> _maxLiveScreensOverride;
	private static ConfigEntry<int> _maxCapturesPerFrameOverride;
	private static ConfigEntry<bool> _adaptiveRefreshBackoff;

	/// <summary>
	/// Current resolved LOD budgets, distance multiplier, and proxy resolution settings.
	/// </summary>
	public static EffectiveLodSettings Current { get; private set; } = new(
		enabled: true,
		maxLiveScreens: 16,
		maxCapturesPerFrame: 2,
		distanceMultiplier: 1.0f,
		resolutionScale: 1.0f,
		maxLargeProxyResolution: 512,
		adaptiveRefreshBackoff: true
	);

	/// <summary>
	/// Binds configuration entries and computes initial effective settings.
	/// </summary>
	public static void Initialize(ConfigFile config) {
		if (config == null) return;
		Dispose();

		_configFile = config;
		_enabled = config.Bind(
			"General",
			"Enabled",
			defaultValue: true,
			"Enable screen LOD culling and snapshot proxies. Disable for vanilla behaviour."
		);
		_followVanillaGraphics = config.Bind(
			"General",
			"FollowVanillaGraphicsSettings",
			defaultValue: true,
			"Scale live canvas budget, LOD distances, and proxy resolution from vanilla graphics settings."
		);
		_distanceScale = config.Bind(
			"General",
			"DistanceScale",
			defaultValue: 1.0f,
			new ConfigDescription(
				"LOD distance multiplier (stacks with Render Distance when FollowVanillaGraphicsSettings is enabled).",
				new AcceptableValueRange<float>(0.25f, 2.5f)
			)
		);
		_maxLiveScreensOverride = config.Bind(
			"General",
			"MaxLiveScreensOverride",
			defaultValue: 0,
			new ConfigDescription(
				"Max simultaneous live screens before peripheral screens use proxies. 0 = auto from Overall Quality (6-16).",
				new AcceptableValueRange<int>(0, 64)
			)
		);
		_maxCapturesPerFrameOverride = config.Bind(
			"General",
			"MaxCapturesPerFrameOverride",
			defaultValue: 0,
			new ConfigDescription(
				"Max proxy captures per frame. 0 = auto from Overall Quality (1-3).",
				new AcceptableValueRange<int>(0, 8)
			)
		);
		_adaptiveRefreshBackoff = config.Bind(
			"General",
			"AdaptiveRefreshBackoff",
			defaultValue: true,
			"Slow proxy refreshes (2.5 s to 12 s) for unchanged screens."
		);

		_configFile.SettingChanged += OnConfigSettingChanged;
		Recompute(notifyManager: false);
	}

	/// <summary>
	/// Unsubscribes from BepInEx configuration change events and releases bound entry references.
	/// </summary>
	public static void Dispose() {
		if (_configFile != null) {
			_configFile.SettingChanged -= OnConfigSettingChanged;
			_configFile = null;
		}
		_enabled = null;
		_followVanillaGraphics = null;
		_distanceScale = null;
		_maxLiveScreensOverride = null;
		_maxCapturesPerFrameOverride = null;
		_adaptiveRefreshBackoff = null;
	}

	/// <summary>
	/// Recomputes effective LOD settings after Stationeers loads or updates graphics settings.
	/// </summary>
	public static void RefreshFromVanillaSettings() {
		if (GameManager.IsBatchMode) return;
		Recompute(notifyManager: true);
	}

	/// <summary>
	/// Handles runtime changes to any bound BepInEx configuration entry.
	/// </summary>
	private static void OnConfigSettingChanged(object sender, SettingChangedEventArgs e) {
		if (GameManager.IsBatchMode) return;
		Recompute(notifyManager: true);
	}

	/// <summary>
	/// Combines BepInEx config values with current vanilla graphics presets and notifies <see cref="ScreenLodManager"/> on changes.
	/// </summary>
	private static void Recompute(bool notifyManager) {
		bool enabled = ReadConfig(_enabled, true);
		bool followVanilla = ReadConfig(_followVanillaGraphics, true);
		float userDistScale = ReadConfig(_distanceScale, 1.0f);
		int liveOverride = ReadConfig(_maxLiveScreensOverride, 0);
		int capturesOverride = ReadConfig(_maxCapturesPerFrameOverride, 0);
		bool adaptiveBackoff = ReadConfig(_adaptiveRefreshBackoff, true);

		ResolveVanillaPresets(
			followVanilla,
			out int autoMaxLive,
			out int autoMaxCaptures,
			out float vanillaDistFactor,
			out float resScale,
			out int maxLargeRes
		);

		EffectiveLodSettings next = ScreenLodMath.BuildEffectiveSettings(
			enabled: enabled,
			userDistanceScale: userDistScale,
			maxLiveOverride: liveOverride,
			maxCapturesOverride: capturesOverride,
			adaptiveRefreshBackoff: adaptiveBackoff,
			autoMaxLive: autoMaxLive,
			autoMaxCaptures: autoMaxCaptures,
			vanillaDistanceFactor: vanillaDistFactor,
			resolutionScale: resScale,
			maxLargeProxyResolution: maxLargeRes
		);

		EffectiveLodSettings prev = Current;
		Current = next;
		if (notifyManager && !prev.Equals(next)) {
			ScreenLodManager.OnSettingsChanged(prev, next);
		}
	}

	/// <summary>
	/// Reads a bound configuration entry or returns <paramref name="fallback"/> when unbound.
	/// </summary>
	private static T ReadConfig<T>(ConfigEntry<T> entry, T fallback) => Stationeers.ModKit.ConfigHelper.Read(entry, fallback);

	/// <summary>
	/// Resolves automatic live/capture budgets, render distance multiplier, and proxy texture resolution
	/// from Stationeers' vanilla graphics presets when <paramref name="followVanilla"/> is enabled.
	/// </summary>
	private static void ResolveVanillaPresets(
		bool followVanilla,
		out int autoMaxLive,
		out int autoMaxCaptures,
		out float vanillaDistFactor,
		out float resScale,
		out int maxLargeRes
	) {
		autoMaxLive = 16;
		autoMaxCaptures = 2;
		vanillaDistFactor = 1.0f;
		resScale = 1.0f;
		maxLargeRes = 512;

		if (!followVanilla || GameManager.IsBatchMode) {
			return;
		}

		Settings.SettingData data = Settings.CurrentData;
		string graphicQuality = data != null ? data.GraphicQuality : null;
		string renderDistance = data != null ? data.RenderDistance : null;
		string textureQuality = data != null ? data.TextureQuality : null;

		if (!ScreenLodMath.TryResolveQualityBudgets(graphicQuality, out autoMaxLive, out autoMaxCaptures)) {
			ScreenLodMath.ResolveQualityBudgetsFromLevel(QualitySettings.GetQualityLevel(), out autoMaxLive, out autoMaxCaptures);
		}
		vanillaDistFactor = ScreenLodMath.ResolveRenderDistanceFactor(renderDistance);
		if (!ScreenLodMath.TryResolveTextureQuality(textureQuality, out resScale, out maxLargeRes)) {
			int mipLimit = QualitySettings.masterTextureLimit;
			ScreenLodMath.ResolveTextureQualityFromMipLimit(mipLimit, out resScale, out maxLargeRes);
		}
	}
}
