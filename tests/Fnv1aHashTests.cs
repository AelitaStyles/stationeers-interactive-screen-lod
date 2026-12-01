// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using Xunit;

namespace ScreenLod.Tests;

public sealed class Fnv1aHashTests {
	[Fact]
	public void Mix_IsDeterministicAndMatchesLittleEndianFnv1aBytes() {
		int value = unchecked((int)0x12345678);
		uint actual = ScreenLodMath.Mix(ScreenLodMath.FnvOffsetBasis, value);

		// Manual 32-bit FNV-1a over bytes 0x78, 0x56, 0x34, 0x12.
		uint expected = 2166136261u;
		unchecked {
			expected = (expected ^ 0x78u) * 16777619u;
			expected = (expected ^ 0x56u) * 16777619u;
			expected = (expected ^ 0x34u) * 16777619u;
			expected = (expected ^ 0x12u) * 16777619u;
		}

		Assert.Equal(expected, actual);
		Assert.Equal(actual, ScreenLodMath.Mix(ScreenLodMath.FnvOffsetBasis, value));
	}

	[Fact]
	public void Mix_IsSensitiveToSingleBitFlipsAndOrder() {
		uint h1 = ScreenLodMath.Mix(ScreenLodMath.FnvOffsetBasis, 100);
		uint h2 = ScreenLodMath.Mix(ScreenLodMath.FnvOffsetBasis, 101);
		Assert.NotEqual(h1, h2);

		uint ab = ScreenLodMath.Mix(ScreenLodMath.Mix(ScreenLodMath.FnvOffsetBasis, 1), 2);
		uint ba = ScreenLodMath.Mix(ScreenLodMath.Mix(ScreenLodMath.FnvOffsetBasis, 2), 1);
		Assert.NotEqual(ab, ba);
	}

	[Fact]
	public void MixString_TreatsNullAndEmptyIdenticallyAndDistinguishesContent() {
		uint nullHash = ScreenLodMath.MixString(ScreenLodMath.FnvOffsetBasis, null);
		uint emptyHash = ScreenLodMath.MixString(ScreenLodMath.FnvOffsetBasis, "");
		Assert.Equal(nullHash, emptyHash);

		uint pressure101 = ScreenLodMath.MixString(ScreenLodMath.FnvOffsetBasis, "101.3 kPa");
		uint pressure102 = ScreenLodMath.MixString(ScreenLodMath.FnvOffsetBasis, "101.4 kPa");
		Assert.NotEqual(pressure101, pressure102);

		// Verify high-byte UTF-16 characters are mixed rather than truncated.
		uint celsius = ScreenLodMath.MixString(ScreenLodMath.FnvOffsetBasis, "21.5 °C");
		uint kelvin = ScreenLodMath.MixString(ScreenLodMath.FnvOffsetBasis, "21.5 K");
		Assert.NotEqual(celsius, kelvin);
	}

	[Fact]
	public void MixString_LengthPrefixPreventsConcatenationCollisions() {
		uint splitA = ScreenLodMath.MixString(ScreenLodMath.MixString(ScreenLodMath.FnvOffsetBasis, "AB"), "C");
		uint splitB = ScreenLodMath.MixString(ScreenLodMath.MixString(ScreenLodMath.FnvOffsetBasis, "A"), "BC");

		Assert.NotEqual(splitA, splitB);
	}

	[Fact]
	public void MixQuantisedVector_IgnoresSubMillimetreNoiseAndDetectsMillimetreShifts() {
		uint baseHash = ScreenLodMath.MixQuantisedVector(ScreenLodMath.FnvOffsetBasis, 1.2340f, -0.5000f, 0.0000f);
		uint subMmNoise = ScreenLodMath.MixQuantisedVector(ScreenLodMath.FnvOffsetBasis, 1.2342f, -0.5001f, 0.0002f);
		uint oneMmShift = ScreenLodMath.MixQuantisedVector(ScreenLodMath.FnvOffsetBasis, 1.2350f, -0.5000f, 0.0000f);

		Assert.Equal(baseHash, subMmNoise);
		Assert.NotEqual(baseHash, oneMmShift);
	}
}
