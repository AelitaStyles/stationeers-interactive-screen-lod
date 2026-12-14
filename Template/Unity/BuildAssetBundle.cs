// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Batch-mode Unity Editor entry point invoked by build.sh to pack staged files
/// under Assets/ (excluding Assets/Editor/) into a single Stationeers AssetBundle.
/// </summary>
public static class StationeersModAssetBuilder {
	/// <summary>
	/// Builds a StandaloneWindows64 LZ4 AssetBundle from all non-editor assets.
	/// Expects <c>-bundleName</c> and <c>-outputDir</c> command-line arguments.
	/// </summary>
	public static void Build() {
		try {
			string bundleName = GetRequiredArg("-bundleName");
			string outputDir = GetRequiredArg("-outputDir");

			AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

			string[] assetPaths = CollectAssetPaths();
			if (assetPaths.Length == 0) {
				throw new InvalidOperationException("No importable assets found under Assets/ (excluding Assets/Editor/).");
			}

			Directory.CreateDirectory(outputDir);

			AssetBundleBuild[] builds = new[] {
				new AssetBundleBuild {
					assetBundleName = bundleName,
					assetNames = assetPaths,
				},
			};

			Debug.Log($"[StationeersModAssetBuilder] Building '{bundleName}' with {assetPaths.Length} asset(s)...");
			for (int i = 0; i < assetPaths.Length; i++) {
				Debug.Log($"[StationeersModAssetBuilder]   + {assetPaths[i]}");
			}

			AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(
				outputDir,
				builds,
				BuildAssetBundleOptions.ChunkBasedCompression,
				BuildTarget.StandaloneWindows64
			);

			if (manifest == null) {
				throw new InvalidOperationException("BuildPipeline.BuildAssetBundles returned null.");
			}

			string outputFile = Path.Combine(outputDir, bundleName);
			if (!File.Exists(outputFile)) {
				throw new FileNotFoundException($"Expected AssetBundle was not created at '{outputFile}'.");
			}

			Debug.Log($"[StationeersModAssetBuilder] Built '{outputFile}' ({new FileInfo(outputFile).Length} bytes).");
		} catch (Exception ex) {
			Debug.LogError($"[StationeersModAssetBuilder] AssetBundle build failed: {ex}");
			EditorApplication.Exit(1);
		}
	}

	/// <summary>
	/// Collects sorted, deduplicated asset paths under Assets/, skipping folders and Assets/Editor/.
	/// </summary>
	private static string[] CollectAssetPaths() {
		string[] guids = AssetDatabase.FindAssets(string.Empty, new[] { "Assets" });
		HashSet<string> unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		List<string> results = new List<string>();

		for (int i = 0; i < guids.Length; i++) {
			string path = AssetDatabase.GUIDToAssetPath(guids[i]);
			if (string.IsNullOrEmpty(path) || AssetDatabase.IsValidFolder(path)) {
				continue;
			}

			if (path.StartsWith("Assets/Editor/", StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			if (unique.Add(path)) {
				results.Add(path);
			}
		}

		results.Sort(StringComparer.OrdinalIgnoreCase);
		return results.ToArray();
	}

	/// <summary>
	/// Returns the value following <paramref name="name"/> in Unity's command-line arguments.
	/// </summary>
	private static string GetRequiredArg(string name) {
		string[] args = Environment.GetCommandLineArgs();
		for (int i = 0; i < args.Length - 1; i++) {
			if (string.Equals(args[i], name, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(args[i + 1])) {
				return args[i + 1];
			}
		}

		throw new ArgumentException($"Missing required command-line argument '{name}'.");
	}
}
