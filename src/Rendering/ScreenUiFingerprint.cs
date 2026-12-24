// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Electrical;
using Assets.Scripts.Objects.Motherboards;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ScreenLod;

/// <summary>
/// Computes zero-allocation 32-bit FNV-1a fingerprints over active UI graphics, text, dynamic textures,
/// and graph line renderers to detect whether a screen's visual contents changed since its last snapshot.
/// </summary>
internal static class ScreenUiFingerprint {
	private static readonly List<Graphic> SharedGraphicsBuffer = new(64);

	/// <summary>
	/// Computes a 32-bit FNV-1a fingerprint of the visible UI hierarchy under <paramref name="screenObj"/>.
	/// </summary>
	public static uint Compute(GameObject screenObj, Thing owner) {
		if (screenObj == null || !screenObj.activeInHierarchy) {
			return 0u;
		}

		uint hash = ScreenLodMath.FnvOffsetBasis;
		SharedGraphicsBuffer.Clear();
		try {
			screenObj.GetComponentsInChildren(includeInactive: false, SharedGraphicsBuffer);
			int count = SharedGraphicsBuffer.Count;
			hash = ScreenLodMath.Mix(hash, count);

			for (int i = 0; i < count; i++) {
				hash = MixGraphic(hash, SharedGraphicsBuffer[i]);
			}
		} finally {
			SharedGraphicsBuffer.Clear();
		}

		return MixGraphDisplay(hash, owner);
	}

	/// <summary>
	/// Releases cached buffer references on session teardown.
	/// </summary>
	public static void ResetSharedResources() {
		SharedGraphicsBuffer.Clear();
	}

	/// <summary>
	/// Mixes identity, colour, layout rect, and concrete graphic content for a single active <see cref="Graphic"/>.
	/// </summary>
	private static uint MixGraphic(uint hash, Graphic graphic) {
		if (graphic == null || !graphic.enabled) {
			return hash;
		}

		hash = ScreenLodMath.Mix(hash, graphic.GetInstanceID());
		Color32 c = graphic.color;
		int packedColor = c.r | (c.g << 8) | (c.b << 16) | (c.a << 24);
		hash = ScreenLodMath.Mix(hash, packedColor);
		hash = MixRectTransform(hash, graphic.rectTransform);
		return MixGraphicContent(hash, graphic);
	}

	/// <summary>
	/// Mixes quantised anchored position and size delta for a UI element's <see cref="RectTransform"/>.
	/// </summary>
	private static uint MixRectTransform(uint hash, RectTransform rt) {
		if (rt == null) {
			return hash;
		}

		Vector2 pos = rt.anchoredPosition;
		Vector2 size = rt.sizeDelta;
		hash = ScreenLodMath.Mix(hash, Mathf.RoundToInt(pos.x * 10f));
		hash = ScreenLodMath.Mix(hash, Mathf.RoundToInt(pos.y * 10f));
		hash = ScreenLodMath.Mix(hash, Mathf.RoundToInt(size.x * 10f));
		return ScreenLodMath.Mix(hash, Mathf.RoundToInt(size.y * 10f));
	}

	/// <summary>
	/// Mixes type-specific text, sprite, or texture state for supported uGUI / TextMeshPro graphic types.
	/// </summary>
	private static uint MixGraphicContent(uint hash, Graphic graphic) {
		if (graphic is TMP_Text tmp) {
			return ScreenLodMath.MixString(hash, tmp.text);
		}
		if (graphic is Text uiText) {
			return ScreenLodMath.MixString(hash, uiText.text);
		}
		if (graphic is Image img) {
			return MixImage(hash, img);
		}
		if (graphic is RawImage raw) {
			return MixRawImage(hash, raw);
		}
		return hash;
	}

	/// <summary>
	/// Mixes sprite identity, fill amount, and texture update counter for a uGUI <see cref="Image"/>.
	/// </summary>
	private static uint MixImage(uint hash, Image img) {
		Sprite sp = img.sprite;
		hash = ScreenLodMath.Mix(hash, sp != null ? sp.GetInstanceID() : 0);
		hash = ScreenLodMath.Mix(hash, Mathf.RoundToInt(img.fillAmount * 1000f));
		Texture mainTex = img.mainTexture;
		hash = ScreenLodMath.Mix(hash, mainTex != null ? unchecked((int)mainTex.updateCount) : 0);
		return hash;
	}

	/// <summary>
	/// Mixes bound texture identity, update counter, and UV rect for a uGUI <see cref="RawImage"/>.
	/// </summary>
	private static uint MixRawImage(uint hash, RawImage raw) {
		Texture tex = raw.texture;
		if (tex != null) {
			hash = ScreenLodMath.Mix(hash, tex.GetInstanceID());
			hash = ScreenLodMath.Mix(hash, unchecked((int)tex.updateCount));
		} else {
			hash = ScreenLodMath.Mix(hash, 0);
		}
		Rect uv = raw.uvRect;
		hash = ScreenLodMath.Mix(hash, Mathf.RoundToInt(uv.x * 1000f));
		hash = ScreenLodMath.Mix(hash, Mathf.RoundToInt(uv.y * 1000f));
		hash = ScreenLodMath.Mix(hash, Mathf.RoundToInt(uv.width * 1000f));
		return ScreenLodMath.Mix(hash, Mathf.RoundToInt(uv.height * 1000f));
	}

	/// <summary>
	/// Mixes sample points from an active <see cref="GraphDisplay"/> line renderer when present.
	/// </summary>
	private static uint MixGraphDisplay(uint hash, Thing owner) {
		if (owner is not Computer { CurrentMotherboard: GraphDisplay gd }) {
			return hash;
		}
		LineRenderer lr = gd.LineRenderer;
		if (lr == null || !lr.gameObject.activeInHierarchy) {
			return hash;
		}

		int posCount = lr.positionCount;
		hash = ScreenLodMath.Mix(hash, posCount);
		if (posCount > 0) {
			hash = MixVector(hash, lr.GetPosition(0));
			hash = MixVector(hash, lr.GetPosition(posCount / 2));
			hash = MixVector(hash, lr.GetPosition(posCount - 1));
		}
		return hash;
	}

	/// <summary>Mixes a millimetre-quantised 3D vector into an FNV-1a fingerprint hash.</summary>
	private static uint MixVector(uint hash, Vector3 v) => ScreenLodMath.MixQuantisedVector(hash, v.x, v.y, v.z);
}
