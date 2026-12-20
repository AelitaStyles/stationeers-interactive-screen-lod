// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using Xunit;

namespace ScreenLod.Tests;

public sealed class LiveBudgetScoringTests {
	[Fact]
	public void ComputeLiveScore_PrefersCloserAndCentredScreens() {
		float centredNear = ScreenLodMath.ComputeLiveScore(distSq: 16f, viewAlignmentCos: 1.0f, liveSizeScale: 1f, wasLive: false);
		float peripheralNear = ScreenLodMath.ComputeLiveScore(distSq: 16f, viewAlignmentCos: 0.2f, liveSizeScale: 1f, wasLive: false);
		float centredFar = ScreenLodMath.ComputeLiveScore(distSq: 100f, viewAlignmentCos: 1.0f, liveSizeScale: 1f, wasLive: false);

		// Lower score wins live budget slots.
		Assert.True(centredNear < peripheralNear);
		Assert.True(centredNear < centredFar);
	}

	[Fact]
	public void ComputeLiveScore_AppliesHysteresisBonusToAlreadyLiveScreens() {
		float newlyVisible = ScreenLodMath.ComputeLiveScore(distSq: 36f, viewAlignmentCos: 0.8f, liveSizeScale: 1f, wasLive: false);
		float alreadyLive = ScreenLodMath.ComputeLiveScore(distSq: 36f, viewAlignmentCos: 0.8f, liveSizeScale: 1f, wasLive: true);

		Assert.Equal(newlyVisible * 0.85f, alreadyLive, precision: 4);
	}

	[Fact]
	public void ComputeLiveScore_ClampsNegativeAlignmentCosToZero() {
		float zeroCos = ScreenLodMath.ComputeLiveScore(distSq: 25f, viewAlignmentCos: 0.0f, liveSizeScale: 1f, wasLive: false);
		float negativeCos = ScreenLodMath.ComputeLiveScore(distSq: 25f, viewAlignmentCos: -0.9f, liveSizeScale: 1f, wasLive: false);

		Assert.Equal(zeroCos, negativeCos, precision: 4);
		Assert.Equal(25f / 0.35f, negativeCos, precision: 3);
	}

	[Fact]
	public void ComputeLiveScore_FavoursPhysicallyLargerScreensAtSameDistance() {
		float standard = ScreenLodMath.ComputeLiveScore(distSq: 49f, viewAlignmentCos: 0.9f, liveSizeScale: 1.0f, wasLive: false);
		float large = ScreenLodMath.ComputeLiveScore(distSq: 49f, viewAlignmentCos: 0.9f, liveSizeScale: 1.45f, wasLive: false);

		Assert.True(large < standard);
	}

	[Fact]
	public void ComputeDesiredProxyResolution_ScalesAndClampsByScreenSizeAndTexturePreset() {
		EffectiveLodSettings highSettings = new(true, 16, 2, 1f, resolutionScale: 1.0f, maxLargeProxyResolution: 512, true);
		EffectiveLodSettings lowSettings = new(true, 6, 1, 1f, resolutionScale: 0.5f, maxLargeProxyResolution: 256, true);

		// Normal computer in ProxyHi.
		Assert.Equal(256, ScreenLodMath.ComputeDesiredProxyResolution(true, 1.0f, ScreenLodMath.ComputerProfile, ScreenLodBand.ProxyHi, highSettings));
		Assert.Equal(128, ScreenLodMath.ComputeDesiredProxyResolution(true, 1.0f, ScreenLodMath.ComputerProfile, ScreenLodBand.ProxyHi, lowSettings));

		// Oversized computer (>= 1.75x) upgrades to MaxLargeProxyResolution.
		Assert.Equal(512, ScreenLodMath.ComputeDesiredProxyResolution(true, 2.0f, ScreenLodMath.ComputerProfile, ScreenLodBand.ProxyHi, highSettings));
		Assert.Equal(128, ScreenLodMath.ComputeDesiredProxyResolution(true, 2.0f, ScreenLodMath.ComputerProfile, ScreenLodBand.ProxyHi, lowSettings));

		// ProxyLoFade clamps to [48, 64].
		Assert.Equal(64, ScreenLodMath.ComputeDesiredProxyResolution(true, 2.0f, ScreenLodMath.ComputerProfile, ScreenLodBand.ProxyLoFade, highSettings));
		Assert.Equal(48, ScreenLodMath.ComputeDesiredProxyResolution(true, 2.0f, ScreenLodMath.ComputerProfile, ScreenLodBand.ProxyLoFade, lowSettings));

		// Tablet ProxyHi at 0.5x scale hits the 64 px floor.
		Assert.Equal(64, ScreenLodMath.ComputeDesiredProxyResolution(false, 1.0f, ScreenLodMath.TabletProfile, ScreenLodBand.ProxyHi, lowSettings));
	}

	[Fact]
	public void ComputeTargetTextureDimensions_PreservesLandscapeAndPortraitAspectRatios() {
		Assert.True(ScreenLodMath.ComputeTargetTextureDimensions(2.0f, 1.0f, 256, out int w1, out int h1));
		Assert.Equal(256, w1);
		Assert.Equal(128, h1);

		Assert.True(ScreenLodMath.ComputeTargetTextureDimensions(1.0f, 2.0f, 256, out int w2, out int h2));
		Assert.Equal(128, w2);
		Assert.Equal(256, h2);

		// Extreme aspect ratio clamps minor axis to 32 px.
		Assert.True(ScreenLodMath.ComputeTargetTextureDimensions(10.0f, 0.2f, 256, out int w3, out int h3));
		Assert.Equal(256, w3);
		Assert.Equal(32, h3);
	}

	[Theory]
	[InlineData(0.01f, 0.5f, 256)]
	[InlineData(0.5f, 0.01f, 256)]
	[InlineData(1.0f, 1.0f, 16)]
	[InlineData(float.NaN, 1.0f, 256)]
	[InlineData(1.0f, float.PositiveInfinity, 256)]
	public void ComputeTargetTextureDimensions_RejectsDegenerateInputs(float worldW, float worldH, int maxAxis) {
		Assert.False(ScreenLodMath.ComputeTargetTextureDimensions(worldW, worldH, maxAxis, out int w, out int h));
		Assert.Equal(0, w);
		Assert.Equal(0, h);
	}
}
