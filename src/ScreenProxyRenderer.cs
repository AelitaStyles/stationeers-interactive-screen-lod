// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Electrical;
using Assets.Scripts.Objects.Motherboards;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace ScreenLod;

/// <summary>
/// Holds the snapshot quad, renderer, and depthless off-screen <see cref="RenderTexture"/> for a single tracked screen.
/// </summary>
internal sealed class ScreenProxy {
	public GameObject Go;
	public MeshRenderer Renderer;
	public RenderTexture Texture;
	public Texture LastBoundTexture;
	public int TextureWidth;
	public int TextureHeight;
	public float LastAlpha = -1f;
	public bool TransformSynced;
	public Vector3 LastSyncPos;
	public Quaternion LastSyncRot;
	public Vector2 LastSyncSize;
	public Vector3 LastSyncScale;

	/// <summary>
	/// Returns <c>true</c> when the proxy owns a created GPU render texture.
	/// </summary>
	public bool HasValidTexture => Texture != null && Texture.IsCreated();

	/// <summary>
	/// Toggles proxy quad visibility via <see cref="MeshRenderer.enabled"/> to avoid GameObject hierarchy churn.
	/// </summary>
	public void SetVisible(bool visible) {
		if (Go == null || Renderer == null) return;
		if (visible) {
			if (!Go.activeSelf) {
				Go.SetActive(true);
			}
			if (!Renderer.enabled) {
				Renderer.enabled = true;
			}
		} else if (Renderer.enabled) {
			Renderer.enabled = false;
		}
	}
}

/// <summary>
/// Manages off-screen orthographic snapshot capture, UI dirty fingerprinting, and shared-material
/// quad proxies for distant or budget-demoted WorldSpace screens.
/// </summary>
internal static class ScreenProxyRenderer {
	private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
	private static readonly int ColorId = Shader.PropertyToID("_Color");
	private static readonly List<Graphic> SharedGraphicsBuffer = new(64);

	private static Camera _captureCam;
	private static Mesh _sharedQuadMesh;
	private static Shader _proxyShader;
	private static Material _sharedProxyMaterial;
	private static MaterialPropertyBlock _sharedPropBlock;

	/// <summary>
	/// Computes the target pixel dimensions for a screen snapshot while preserving physical aspect ratio.
	/// </summary>
	public static bool ComputeTargetDimensions(RectTransform rectTf, int maxAxisResolution, out int texW, out int texH, out float worldW, out float worldH) {
		texW = 0;
		texH = 0;
		worldW = 0f;
		worldH = 0f;
		if (rectTf == null || maxAxisResolution < 32) {
			return false;
		}

		Rect rect = rectTf.rect;
		Vector3 lossy = rectTf.lossyScale;
		worldW = Mathf.Abs(rect.width * lossy.x);
		worldH = Mathf.Abs(rect.height * lossy.y);
		return ScreenLodMath.ComputeTargetTextureDimensions(worldW, worldH, maxAxisResolution, out texW, out texH);
	}

	/// <summary>
	/// Captures an already-active, layout-ready <paramref name="screenObj"/> into <paramref name="proxy"/>'s
	/// depthless <see cref="RenderTexture"/> via a pooled temporary depth target.
	/// </summary>
	public static bool CapturePrepared(ScreenProxy proxy, Thing owner, RectTransform rectTf, GameObject screenObj, int resolution) {
		if (proxy == null || owner == null || rectTf == null || screenObj == null || !screenObj.activeInHierarchy) {
			return false;
		}

		if (!ComputeTargetDimensions(rectTf, resolution, out int texW, out int texH, out float worldW, out float worldH)) {
			return false;
		}

		if (!EnsureProxyObjects(proxy, owner, rectTf, screenObj)) {
			return false;
		}
		EnsureCaptureCamera();

		bool allocatedNewTexture = false;
		if (!proxy.HasValidTexture || proxy.TextureWidth != texW || proxy.TextureHeight != texH) {
			ReleaseTexture(proxy);
			RenderTexture rt = new(texW, texH, 0, RenderTextureFormat.ARGB32) {
				filterMode = FilterMode.Bilinear,
				wrapMode = TextureWrapMode.Clamp,
				useMipMap = false,
				autoGenerateMips = false,
				name = $"ScreenLod_Proxy_{owner.ReferenceId}_{texW}x{texH}"
			};
			rt.Create();
			proxy.Texture = rt;
			proxy.TextureWidth = texW;
			proxy.TextureHeight = texH;
			proxy.LastBoundTexture = null;
			allocatedNewTexture = true;
		}

		bool wasRendererEnabled = proxy.Renderer != null && proxy.Renderer.enabled;
		RenderTexture prevRt = RenderTexture.active;
		RenderTexture tempRt = RenderTexture.GetTemporary(texW, texH, 16, RenderTextureFormat.ARGB32);

		try {
			if (wasRendererEnabled) {
				proxy.Renderer.enabled = false;
			}

			Rect rect = rectTf.rect;
			Vector3 centreWorld = rectTf.TransformPoint(new Vector3(rect.center.x, rect.center.y, 0f));
			Vector3 screenForward = rectTf.forward;
			Vector3 screenUp = rectTf.up;

			_captureCam.transform.SetPositionAndRotation(
				centreWorld - screenForward * 0.08f,
				Quaternion.LookRotation(screenForward, screenUp)
			);
			_captureCam.orthographic = true;
			_captureCam.orthographicSize = worldH * 0.5f;
			_captureCam.aspect = worldW / worldH;
			_captureCam.nearClipPlane = 0.005f;
			_captureCam.farClipPlane = 0.16f;
			_captureCam.cullingMask = 1 << screenObj.layer;
			_captureCam.targetTexture = tempRt;
			_captureCam.Render();

			if (SystemInfo.copyTextureSupport != CopyTextureSupport.None) {
				Graphics.CopyTexture(tempRt, 0, 0, proxy.Texture, 0, 0);
			} else {
				Graphics.Blit(tempRt, proxy.Texture);
			}
			return true;
		} catch (Exception ex) {
			if (allocatedNewTexture) {
				ReleaseTexture(proxy);
			}
			ScreenLodPlugin.Log?.LogWarning($"Screen proxy capture failed for {owner.PrefabName}: {ex.Message}");
			return false;
		} finally {
			if (_captureCam != null) {
				_captureCam.targetTexture = null;
			}
			RenderTexture.active = prevRt;
			RenderTexture.ReleaseTemporary(tempRt);
			if (wasRendererEnabled && proxy.Renderer != null) {
				proxy.Renderer.enabled = true;
			}
		}
	}

	/// <summary>
	/// Computes a zero-allocation 32-bit FNV-1a fingerprint over active UI graphics, text, dynamic textures,
	/// and graph line renderers to detect whether a screen's visual contents changed since its last snapshot.
	/// </summary>
	public static uint ComputeUiFingerprint(GameObject screenObj, Thing owner) {
		if (screenObj == null || !screenObj.activeInHierarchy) {
			return 0u;
		}

		uint hash = ScreenLodMath.FnvOffsetBasis;
		SharedGraphicsBuffer.Clear();
		try {
			screenObj.GetComponentsInChildren(includeInactive: false, SharedGraphicsBuffer);
			int count = SharedGraphicsBuffer.Count;
			hash = Mix(hash, count);

			for (int i = 0; i < count; i++) {
				Graphic g = SharedGraphicsBuffer[i];
				if (g == null || !g.enabled) continue;

				hash = Mix(hash, g.GetInstanceID());
				Color32 c = g.color;
				int packedColor = c.r | (c.g << 8) | (c.b << 16) | (c.a << 24);
				hash = Mix(hash, packedColor);

				RectTransform rt = g.rectTransform;
				if (rt != null) {
					Vector2 pos = rt.anchoredPosition;
					Vector2 size = rt.sizeDelta;
					hash = Mix(hash, Mathf.RoundToInt(pos.x * 10f));
					hash = Mix(hash, Mathf.RoundToInt(pos.y * 10f));
					hash = Mix(hash, Mathf.RoundToInt(size.x * 10f));
					hash = Mix(hash, Mathf.RoundToInt(size.y * 10f));
				}

				if (g is TMP_Text tmp) {
					hash = MixString(hash, tmp.text);
				} else if (g is Text uiText) {
					hash = MixString(hash, uiText.text);
				} else if (g is Image img) {
					Sprite sp = img.sprite;
					hash = Mix(hash, sp != null ? sp.GetInstanceID() : 0);
					hash = Mix(hash, Mathf.RoundToInt(img.fillAmount * 1000f));
					Texture mainTex = img.mainTexture;
					if (mainTex != null) {
						hash = Mix(hash, unchecked((int)mainTex.updateCount));
					}
				} else if (g is RawImage raw) {
					Texture tex = raw.texture;
					if (tex != null) {
						hash = Mix(hash, tex.GetInstanceID());
						hash = Mix(hash, unchecked((int)tex.updateCount));
					}
					Rect uv = raw.uvRect;
					hash = Mix(hash, Mathf.RoundToInt(uv.x * 1000f));
					hash = Mix(hash, Mathf.RoundToInt(uv.y * 1000f));
					hash = Mix(hash, Mathf.RoundToInt(uv.width * 1000f));
					hash = Mix(hash, Mathf.RoundToInt(uv.height * 1000f));
				}
			}
		} finally {
			SharedGraphicsBuffer.Clear();
		}

		if (owner is Computer { CurrentMotherboard: GraphDisplay gd }
			&& gd.LineRenderer != null
			&& gd.LineRenderer.gameObject.activeInHierarchy) {
			int posCount = gd.LineRenderer.positionCount;
			hash = Mix(hash, posCount);
			if (posCount > 0) {
				hash = MixVector(hash, gd.LineRenderer.GetPosition(0));
				hash = MixVector(hash, gd.LineRenderer.GetPosition(posCount / 2));
				hash = MixVector(hash, gd.LineRenderer.GetPosition(posCount - 1));
			}
		}

		return hash;
	}

	/// <summary>
	/// Synchronises the proxy quad's transform, texture, and opacity via a shared <see cref="MaterialPropertyBlock"/>,
	/// and makes the proxy renderer visible.
	/// </summary>
	public static void SyncAndShow(ScreenProxy proxy, RectTransform rectTf, float alpha) {
		if (proxy == null || proxy.Go == null || proxy.Renderer == null || !proxy.HasValidTexture || rectTf == null) {
			return;
		}

		Transform st = rectTf.transform;
		Vector2 rectSize = rectTf.rect.size;
		if (!proxy.TransformSynced
			|| st.position != proxy.LastSyncPos
			|| st.rotation != proxy.LastSyncRot
			|| rectSize != proxy.LastSyncSize
			|| st.lossyScale != proxy.LastSyncScale) {
			SyncTransform(proxy, rectTf);
		}

		bool alphaChanged = Mathf.Abs(alpha - proxy.LastAlpha) > 0.01f
			|| (alpha <= 0f && proxy.LastAlpha > 0f)
			|| (alpha >= 1f && proxy.LastAlpha < 1f);
		bool textureChanged = proxy.LastBoundTexture != proxy.Texture;

		if (alphaChanged || textureChanged) {
			_sharedPropBlock ??= new MaterialPropertyBlock();
			_sharedPropBlock.Clear();
			_sharedPropBlock.SetTexture(MainTexId, proxy.Texture);
			_sharedPropBlock.SetColor(ColorId, new Color(1f, 1f, 1f, alpha));
			proxy.Renderer.SetPropertyBlock(_sharedPropBlock);
			proxy.LastAlpha = alpha;
			proxy.LastBoundTexture = proxy.Texture;
		}

		proxy.SetVisible(true);
	}

	/// <summary>
	/// Hides the proxy quad and frees its GPU render texture.
	/// </summary>
	public static void HideAndRelease(ScreenProxy proxy) {
		if (proxy == null) return;
		proxy.SetVisible(false);
		ReleaseTexture(proxy);
	}

	/// <summary>
	/// Releases the render texture owned by <paramref name="proxy"/>.
	/// </summary>
	public static void ReleaseTexture(ScreenProxy proxy) {
		if (proxy?.Texture == null) return;
		if (proxy.Renderer != null && proxy.LastBoundTexture == proxy.Texture) {
			_sharedPropBlock ??= new MaterialPropertyBlock();
			_sharedPropBlock.Clear();
			proxy.Renderer.SetPropertyBlock(_sharedPropBlock);
		}
		proxy.LastBoundTexture = null;
		proxy.Texture.Release();
		Object.Destroy(proxy.Texture);
		proxy.Texture = null;
		proxy.TextureWidth = 0;
		proxy.TextureHeight = 0;
	}

	/// <summary>
	/// Destroys all per-screen Unity objects allocated for <paramref name="proxy"/>.
	/// </summary>
	public static void Destroy(ScreenProxy proxy) {
		if (proxy == null) return;
		ReleaseTexture(proxy);
		if (proxy.Go != null) {
			Object.Destroy(proxy.Go);
			proxy.Go = null;
			proxy.Renderer = null;
		}
	}

	/// <summary>
	/// Destroys shared capture camera, quad mesh, and proxy material resources on session teardown.
	/// </summary>
	public static void ResetSharedResources() {
		SharedGraphicsBuffer.Clear();
		if (_captureCam != null) {
			Object.Destroy(_captureCam.gameObject);
			_captureCam = null;
		}
		if (_sharedQuadMesh != null) {
			Object.Destroy(_sharedQuadMesh);
			_sharedQuadMesh = null;
		}
		if (_sharedProxyMaterial != null) {
			Object.Destroy(_sharedProxyMaterial);
			_sharedProxyMaterial = null;
		}
		_sharedPropBlock = null;
	}

	/// <summary>
	/// Lazily creates the proxy quad GameObject and renderer bound to the shared proxy material.
	/// </summary>
	private static bool EnsureProxyObjects(ScreenProxy proxy, Thing owner, RectTransform rectTf, GameObject screenObj) {
		Material sharedMat = GetSharedProxyMaterial();
		if (sharedMat == null) {
			return false;
		}

		if (proxy.Go != null && proxy.Renderer != null) {
			if (proxy.Renderer.sharedMaterial != sharedMat) {
				proxy.Renderer.sharedMaterial = sharedMat;
			}
			return true;
		}

		Transform parent = rectTf.parent != null ? rectTf.parent : owner.ThingTransform;
		GameObject go = new("ScreenLod_Proxy");
		go.transform.SetParent(parent, worldPositionStays: false);
		go.layer = screenObj.layer;

		MeshFilter mf = go.AddComponent<MeshFilter>();
		mf.sharedMesh = GetSharedQuadMesh();

		MeshRenderer mr = go.AddComponent<MeshRenderer>();
		mr.shadowCastingMode = ShadowCastingMode.Off;
		mr.receiveShadows = false;
		mr.lightProbeUsage = LightProbeUsage.Off;
		mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
		mr.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
		mr.sharedMaterial = sharedMat;
		mr.enabled = false;

		go.SetActive(true);
		proxy.Go = go;
		proxy.Renderer = mr;
		proxy.LastAlpha = -1f;
		proxy.LastBoundTexture = null;
		SyncTransform(proxy, rectTf);
		return true;
	}

	/// <summary>
	/// Aligns the proxy quad's world pose and scale to match <paramref name="rectTf"/>.
	/// </summary>
	private static void SyncTransform(ScreenProxy proxy, RectTransform rectTf) {
		if (proxy.Go == null || rectTf == null) return;

		Rect rect = rectTf.rect;
		Transform st = rectTf.transform;
		Transform pt = proxy.Go.transform;

		Vector3 localCentre = new(rect.center.x, rect.center.y, -0.5f);
		pt.position = st.TransformPoint(localCentre);
		pt.rotation = st.rotation;

		Vector3 lossy = st.lossyScale;
		Vector3 parentScale = pt.parent != null ? pt.parent.lossyScale : Vector3.one;
		float sx = Mathf.Abs(parentScale.x) > 0.0001f ? (rect.width * lossy.x) / parentScale.x : rect.width;
		float sy = Mathf.Abs(parentScale.y) > 0.0001f ? (rect.height * lossy.y) / parentScale.y : rect.height;
		pt.localScale = new Vector3(sx, sy, 1f);

		proxy.LastSyncPos = st.position;
		proxy.LastSyncRot = st.rotation;
		proxy.LastSyncSize = rect.size;
		proxy.LastSyncScale = lossy;
		proxy.TransformSynced = true;
	}

	/// <summary>
	/// Lazily creates the shared off-screen orthographic camera used to capture screen snapshots.
	/// </summary>
	private static void EnsureCaptureCamera() {
		if (_captureCam != null) return;
		GameObject camGo = new("ScreenLod_CaptureCam");
		Object.DontDestroyOnLoad(camGo);
		Camera cam = camGo.AddComponent<Camera>();
		cam.enabled = false;
		cam.clearFlags = CameraClearFlags.SolidColor;
		cam.backgroundColor = new Color(0.055f, 0.06f, 0.07f, 1f);
		cam.allowHDR = false;
		cam.allowMSAA = false;
		_captureCam = cam;
	}

	/// <summary>
	/// Returns the shared unit quad mesh facing -Z to match WorldSpace Canvas orientation.
	/// </summary>
	private static Mesh GetSharedQuadMesh() {
		if (_sharedQuadMesh != null) return _sharedQuadMesh;
		Mesh mesh = new() { name = "ScreenLod_ProxyQuad" };
		mesh.vertices = new[] {
			new Vector3(-0.5f, -0.5f, 0f),
			new Vector3( 0.5f, -0.5f, 0f),
			new Vector3( 0.5f,  0.5f, 0f),
			new Vector3(-0.5f,  0.5f, 0f)
		};
		mesh.uv = new[] {
			new Vector2(0f, 0f),
			new Vector2(1f, 0f),
			new Vector2(1f, 1f),
			new Vector2(0f, 1f)
		};
		// Front face normal points towards -Z to match WorldSpace Canvas facing.
		mesh.triangles = new[] { 0, 3, 2, 0, 2, 1 };
		mesh.RecalculateNormals();
		mesh.RecalculateBounds();
		_sharedQuadMesh = mesh;
		return _sharedQuadMesh;
	}

	/// <summary>
	/// Returns the shared unlit UI material used by all proxy quads.
	/// </summary>
	private static Material GetSharedProxyMaterial() {
		if (_sharedProxyMaterial != null) {
			return _sharedProxyMaterial;
		}
		_proxyShader ??= Shader.Find("UI/Default");
		if (_proxyShader == null) {
			return null;
		}
		_sharedProxyMaterial = new Material(_proxyShader) {
			name = "ScreenLod_ProxyMat",
			color = Color.white
		};
		return _sharedProxyMaterial;
	}

	private static uint Mix(uint hash, int value) => ScreenLodMath.Mix(hash, value);

	private static uint MixString(uint hash, string text) => ScreenLodMath.MixString(hash, text);

	private static uint MixVector(uint hash, Vector3 v) => ScreenLodMath.MixQuantisedVector(hash, v.x, v.y, v.z);
}
