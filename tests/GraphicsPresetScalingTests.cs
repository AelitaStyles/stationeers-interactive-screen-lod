// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using Xunit;

namespace ScreenLod.Tests;

public sealed class GraphicsPresetScalingTests {
	[Theory]
	[InlineData("Fastest", 6, 1)]
	[InlineData("fast", 6, 1)]
	[InlineData("Simple", 10, 2)]
	[InlineData("Good", 12, 2)]
	[InlineData("Beautiful", 16, 2)]
	[InlineData("FANTASTIC", 16, 3)]
	public void TryResolveQualityBudgets_MatchesKnownPresetsCaseInsensitively(
		string preset,
		int expectedLive,
		int expectedCaptures
	) {
		bool matched = ScreenLodMath.TryResolveQualityBudgets(preset, out int maxLive, out int maxCaptures);

		Assert.True(matched);
		Assert.Equal(expectedLive, maxLive);
		Assert.Equal(expectedCaptures, maxCaptures);
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("Custom")]
	public void TryResolveQualityBudgets_ReturnsFalseForUnknownPreset(string preset) {
		bool matched = ScreenLodMath.TryResolveQualityBudgets(preset, out _, out _);

		Assert.False(matched);
	}

	[Theory]
	[InlineData(0, 6, 1)]
	[InlineData(1, 6, 1)]
	[InlineData(2, 10, 2)]
	[InlineData(3, 12, 2)]
	[InlineData(4, 16, 2)]
	[InlineData(5, 16, 3)]
	[InlineData(99, 16, 3)]
	public void ResolveQualityBudgetsFromLevel_MapsNumericLevelsCorrectly(
		int level,
		int expectedLive,
		int expectedCaptures
	) {
		ScreenLodMath.ResolveQualityBudgetsFromLevel(level, out int maxLive, out int maxCaptures);

		Assert.Equal(expectedLive, maxLive);
		Assert.Equal(expectedCaptures, maxCaptures);
	}

	[Theory]
	[InlineData("Lowest", 0.65f)]
	[InlineData("low", 0.80f)]
	[InlineData("Medium", 0.90f)]
	[InlineData("High", 1.00f)]
	[InlineData("EXTREME", 1.25f)]
	[InlineData(null, 1.00f)]
	[InlineData("", 1.00f)]
	[InlineData("Unknown", 1.00f)]
	public void ResolveRenderDistanceFactor_MapsPresetsAndDefaultsToOne(string preset, float expected) {
		float factor = ScreenLodMath.ResolveRenderDistanceFactor(preset);

		Assert.Equal(expected, factor, precision: 4);
	}

	[Theory]
	[InlineData("Low", 0.50f, 256)]
	[InlineData("medium", 0.75f, 256)]
	[InlineData("High", 1.00f, 512)]
	[InlineData("Very High", 1.00f, 512)]
	public void TryResolveTextureQuality_MapsKnownPresets(string preset, float expectedScale, int expectedMaxLarge) {
		bool matched = ScreenLodMath.TryResolveTextureQuality(preset, out float scale, out int maxLarge);

		Assert.True(matched);
		Assert.Equal(expectedScale, scale, precision: 4);
		Assert.Equal(expectedMaxLarge, maxLarge);
	}

	[Theory]
	[InlineData(0, 1.00f, 512)]
	[InlineData(1, 0.75f, 256)]
	[InlineData(2, 0.50f, 256)]
	[InlineData(4, 0.50f, 256)]
	public void ResolveTextureQualityFromMipLimit_MapsMipLimits(int mipLimit, float expectedScale, int expectedMaxLarge) {
		ScreenLodMath.ResolveTextureQualityFromMipLimit(mipLimit, out float scale, out int maxLarge);

		Assert.Equal(expectedScale, scale, precision: 4);
		Assert.Equal(expectedMaxLarge, maxLarge);
	}

	[Fact]
	public void ComputeEffectiveSettings_CombinesVanillaPresetsAndClampsDistanceMultiplier() {
		EffectiveLodSettings extremeBoosted = ScreenLodMath.ComputeEffectiveSettings(
			enabled: true,
			followVanilla: true,
			userDistanceScale: 10.0f, // clamps to 2.5f; 1.25 * 2.5 = 3.125 -> clamps to 3.0f
			maxLiveOverride: 0,
			maxCapturesOverride: 0,
			adaptiveRefreshBackoff: true,
			graphicQuality: "Fantastic",
			fallbackQualityLevel: 0,
			renderDistance: "Extreme",
			textureQuality: "Very High",
			fallbackMipLimit: 2
		);

		Assert.True(extremeBoosted.Enabled);
		Assert.Equal(16, extremeBoosted.MaxLiveScreens);
		Assert.Equal(3, extremeBoosted.MaxCapturesPerFrame);
		Assert.Equal(3.0f, extremeBoosted.DistanceMultiplier, precision: 4);
		Assert.Equal(1.0f, extremeBoosted.ResolutionScale, precision: 4);
		Assert.Equal(512, extremeBoosted.MaxLargeProxyResolution);

		EffectiveLodSettings lowestShrunk = ScreenLodMath.ComputeEffectiveSettings(
			enabled: true,
			followVanilla: true,
			userDistanceScale: 0.05f, // clamps to 0.25f; 0.65 * 0.25 = 0.1625 -> clamps to 0.2f
			maxLiveOverride: 0,
			maxCapturesOverride: 0,
			adaptiveRefreshBackoff: false,
			graphicQuality: "Fastest",
			fallbackQualityLevel: 5,
			renderDistance: "Lowest",
			textureQuality: "Low",
			fallbackMipLimit: 0
		);

		Assert.Equal(6, lowestShrunk.MaxLiveScreens);
		Assert.Equal(1, lowestShrunk.MaxCapturesPerFrame);
		Assert.Equal(0.2f, lowestShrunk.DistanceMultiplier, precision: 4);
		Assert.Equal(0.50f, lowestShrunk.ResolutionScale, precision: 4);
		Assert.Equal(256, lowestShrunk.MaxLargeProxyResolution);
		Assert.False(lowestShrunk.AdaptiveRefreshBackoff);
	}

	[Fact]
	public void ComputeEffectiveSettings_OverridesTakePrecedenceAndClampBounds() {
		EffectiveLodSettings settings = ScreenLodMath.ComputeEffectiveSettings(
			enabled: true,
			followVanilla: true,
			userDistanceScale: 1.0f,
			maxLiveOverride: 100, // clamps to 64
			maxCapturesOverride: 20, // clamps to 8
			adaptiveRefreshBackoff: true,
			graphicQuality: "Fastest",
			fallbackQualityLevel: 0,
			renderDistance: "Medium",
			textureQuality: "Medium",
			fallbackMipLimit: 0
		);

		Assert.Equal(64, settings.MaxLiveScreens);
		Assert.Equal(8, settings.MaxCapturesPerFrame);
		Assert.Equal(0.90f, settings.DistanceMultiplier, precision: 4);
	}

	[Fact]
	public void ComputeEffectiveSettings_IgnoresVanillaWhenFollowVanillaIsDisabled() {
		EffectiveLodSettings settings = ScreenLodMath.ComputeEffectiveSettings(
			enabled: true,
			followVanilla: false,
			userDistanceScale: 1.5f,
			maxLiveOverride: 0,
			maxCapturesOverride: 0,
			adaptiveRefreshBackoff: true,
			graphicQuality: "Fastest",
			fallbackQualityLevel: 0,
			renderDistance: "Lowest",
			textureQuality: "Low",
			fallbackMipLimit: 2
		);

		Assert.Equal(16, settings.MaxLiveScreens);
		Assert.Equal(2, settings.MaxCapturesPerFrame);
		Assert.Equal(1.5f, settings.DistanceMultiplier, precision: 4);
		Assert.Equal(1.0f, settings.ResolutionScale, precision: 4);
		Assert.Equal(512, settings.MaxLargeProxyResolution);
	}

	[Fact]
	public void EffectiveLodSettings_EqualityUsesFloatApproximation() {
		EffectiveLodSettings a = new(true, 16, 2, 1.0f, 0.75f, 256, true);
		EffectiveLodSettings b = new(true, 16, 2, 1.0f + 1e-7f, 0.75f, 256, true);
		EffectiveLodSettings c = new(true, 12, 2, 1.0f, 0.75f, 256, true);

		Assert.True(a.Equals(b));
		Assert.False(a.Equals(c));
	}
}
