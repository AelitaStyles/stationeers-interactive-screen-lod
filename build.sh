#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CONFIG="Release"
BUILD_ASSETS=false
ASSETS_ONLY=false
DUMP_QUERY=""
DUMP_TYPE="all"
NO_BLEND=false
GAME_DIR="${STATIONEERS_DIR:-}"
RUN_TESTS="auto"
TEST_ONLY=false
SKIP_BUILD=false
SKIP_DEPLOY=false
MODS_DIR="${STATIONEERS_MODS_DIR:-}"
BUNDLE_NAME=""
UNITY_EDITOR="${UNITY_EDITOR:-}"
UNITY_VERSION="${UNITY_VERSION:-2022.3.62f3}"

usage() {
	cat <<EOF
Usage: $(basename "$0") [options]

Build, test, and deploy the mod, pack AssetBundles, or dump game assets.

Options:
	-a, --assets                   Pack Assets/Build/ into Assets/<assembly>.assets
	    --assets-only              Pack AssetBundle only
	    --bundle-name <name>       Bundle filename (default: <assembly>.assets)
	    --unity <path>             Unity Editor binary
	    --unity-version <ver>      Unity Editor version (default: 2022.3.62f3)
	-d, --dump <pattern>           Dump matching game assets to Assets/Raw/
	    --dump-type <type>         all, prefab, audio, texture, mesh (default: all)
	    --no-blend                 Export hierarchy.json + .obj instead of .blend
	    --game-dir <path>          Stationeers install directory
	-t, --test                     Run tests/**/*.csproj (auto when present)
	    --test-only                Run tests only
	    --no-test                  Skip tests
	-c, --config <Debug|Release>   Build configuration (default: Release)
	-m, --mods-dir <path>          Stationeers mods directory
	    --no-build                 Deploy existing build output
	    --no-deploy                Skip deployment
	-h, --help                     Show help

Environment:
	STATIONEERS_DIR, STATIONEERS_MODS_DIR, UNITY_EDITOR, UNITY_VERSION
EOF
}

while [[ $# -gt 0 ]]; do
	case "$1" in
		-a|--assets)
			BUILD_ASSETS=true
			shift
			;;
		--assets-only)
			BUILD_ASSETS=true
			ASSETS_ONLY=true
			shift
			;;
		--bundle-name)
			BUNDLE_NAME="${2:?Missing value for $1}"
			shift 2
			;;
		--unity)
			UNITY_EDITOR="${2:?Missing value for $1}"
			shift 2
			;;
		--unity-version)
			UNITY_VERSION="${2:?Missing value for $1}"
			shift 2
			;;
		-d|--dump)
			DUMP_QUERY="${2:?Missing value for $1}"
			shift 2
			;;
		--dump-type)
			DUMP_TYPE="${2:?Missing value for $1}"
			shift 2
			;;
		--no-blend)
			NO_BLEND=true
			shift
			;;
		--game-dir)
			GAME_DIR="${2:?Missing value for $1}"
			shift 2
			;;
		-t|--test)
			RUN_TESTS="always"
			shift
			;;
		--test-only)
			RUN_TESTS="always"
			TEST_ONLY=true
			shift
			;;
		--no-test)
			RUN_TESTS="never"
			shift
			;;
		-c|--config)
			CONFIG="${2:?Missing value for $1}"
			shift 2
			;;
		-m|--mods-dir)
			MODS_DIR="${2:?Missing value for $1}"
			shift 2
			;;
		--no-build)
			SKIP_BUILD=true
			shift
			;;
		--no-deploy)
			SKIP_DEPLOY=true
			shift
			;;
		-h|--help)
			usage
			exit 0
			;;
		*)
			echo "Error: Unknown option '$1'" >&2
			usage >&2
			exit 1
			;;
	esac
done

# Read the first matching XML property value from the mod's .props file.
read_prop() {
	sed -n "s/.*<$1>\\([^<]*\\)<\\/$1>.*/\\1/p" "$PROPS_FILE" | head -n 1 | tr -d '\r\n'
}

CSPROJ_FILE="$(find "$SCRIPT_DIR" -maxdepth 1 -type f -name '*.csproj' | sort | head -n 1)"
if [[ -z "$CSPROJ_FILE" ]]; then
	echo "Error: Could not find a .csproj file in $SCRIPT_DIR" >&2
	exit 1
fi

PROPS_FILE="$(find "$SCRIPT_DIR" -maxdepth 1 -type f -name '*.props' ! -name 'Directory.Build.props' | sort | head -n 1)"
if [[ -z "$PROPS_FILE" ]]; then
	echo "Error: Could not find a mod .props file in $SCRIPT_DIR" >&2
	exit 1
fi

ASSEMBLY_NAME="$(read_prop AssemblyName)"
if [[ -z "$ASSEMBLY_NAME" ]]; then
	echo "Error: Could not determine <AssemblyName> from $PROPS_FILE" >&2
	exit 1
fi

if [[ -z "$BUNDLE_NAME" ]]; then
	BUNDLE_NAME="$(printf '%s' "$ASSEMBLY_NAME" | tr '[:upper:]' '[:lower:]').assets"
else
	# Unity's BuildPipeline always emits lowercase bundle filenames
	BUNDLE_NAME="$(printf '%s' "$BUNDLE_NAME" | tr '[:upper:]' '[:lower:]')"
fi

# Print the Unity Editor executable inside a single Hub version directory, if present.
find_unity_in_version_dir() {
	local ver_dir="$1"
	local candidate
	for candidate in \
		"$ver_dir/Editor/Unity" \
		"$ver_dir/Unity.app/Contents/MacOS/Unity" \
		"$ver_dir/Editor/Unity.exe"; do
		if [[ -x "$candidate" ]]; then
			printf '%s' "$candidate"
			return 0
		fi
	done
	return 1
}

# Locate Unity Editor for UNITY_VERSION, falling back to the newest installed 2022.3.x.
detect_unity_editor() {
	local hub_roots=(
		"$HOME/Unity/Hub/Editor"
		"/opt/Unity/Hub/Editor"
		"/Applications/Unity/Hub/Editor"
		"/c/Program Files/Unity/Hub/Editor"
	)

	local root ver
	for root in "${hub_roots[@]}"; do
		[[ -d "$root" ]] || continue
		if find_unity_in_version_dir "$root/$UNITY_VERSION"; then
			return 0
		fi
	done

	for root in "${hub_roots[@]}"; do
		[[ -d "$root" ]] || continue
		while IFS= read -r ver; do
			if find_unity_in_version_dir "$root/$ver"; then
				return 0
			fi
		done < <(find "$root" -mindepth 1 -maxdepth 1 -type d -name '2022.3.*' -printf '%f\n' 2>/dev/null | sort -Vr)
	done

	return 1
}

build_asset_bundle() {
	local build_src="$SCRIPT_DIR/Assets/Build"
	local builder_script="$SCRIPT_DIR/Template/Unity/BuildAssetBundle.cs"

	if [[ ! -d "$build_src" ]]; then
		echo "Error: Assets/Build directory not found at $build_src" >&2
		exit 1
	fi

	if [[ ! -f "$builder_script" ]]; then
		echo "Error: Unity AssetBundle builder script not found at $builder_script" >&2
		exit 1
	fi

	local has_assets
	has_assets="$(find "$build_src" -type f \
		! -name '.gitkeep' \
		! -name 'README.md' \
		! -name '.DS_Store' \
		! -name 'Thumbs.db' \
		! -name '*.meta' \
		-print -quit)"

	if [[ -z "$has_assets" ]]; then
		echo "Error: No files to bundle in $build_src." >&2
		echo "Place export-ready assets (e.g. .fbx, .wav, .ogg, .png, .prefab) in Assets/Build/ and retry." >&2
		exit 1
	fi

	local use_unity_cli=false
	if [[ -n "$UNITY_EDITOR" ]]; then
		if [[ ! -x "$UNITY_EDITOR" ]]; then
			echo "Error: Configured Unity Editor is not executable: $UNITY_EDITOR" >&2
			exit 1
		fi
	elif UNITY_EDITOR="$(detect_unity_editor)"; then
		:
	elif command -v unity >/dev/null 2>&1; then
		use_unity_cli=true
	else
		echo "Error: Could not locate Unity Editor ($UNITY_VERSION) or the 'unity' CLI." >&2
		echo "Install Unity $UNITY_VERSION via Unity Hub, pass --unity <path>, or set UNITY_EDITOR." >&2
		exit 1
	fi

	local unity_project="$SCRIPT_DIR/obj/unity-bundle"
	local unity_assets="$unity_project/Assets"
	local unity_editor_dir="$unity_assets/Editor"
	local unity_out="$unity_project/Out"
	local unity_log="$unity_project/build.log"

	mkdir -p "$unity_project/ProjectSettings" "$unity_editor_dir"
	printf 'm_EditorVersion: %s\n' "$UNITY_VERSION" > "$unity_project/ProjectSettings/ProjectVersion.txt"

	# Stage Assets/Build/ into the scratch Unity project while preserving Assets/Editor/ and .meta caches
	if command -v rsync >/dev/null 2>&1; then
		rsync -a --delete \
			--exclude='/Editor' \
			--exclude='/Editor.meta' \
			--exclude='*.meta' \
			--exclude='.gitkeep' \
			--exclude='README.md' \
			--exclude='.DS_Store' \
			--exclude='Thumbs.db' \
			"$build_src/" "$unity_assets/"
	else
		find "$unity_assets" -mindepth 1 -maxdepth 1 ! -name 'Editor' ! -name 'Editor.meta' -exec rm -rf {} +
		cp -a "$build_src/." "$unity_assets/"
		find "$unity_assets" -type f \( -name '.gitkeep' -o -name 'README.md' -o -name '.DS_Store' -o -name 'Thumbs.db' \) -delete
	fi

	cp "$builder_script" "$unity_editor_dir/BuildAssetBundle.cs"
	rm -rf "$unity_out"
	mkdir -p "$unity_out"

	echo "Building Unity AssetBundle '$BUNDLE_NAME' from Assets/Build/..."
	local rc=0
	if [[ "$use_unity_cli" == true ]]; then
		unity run \
			--editor-version "$UNITY_VERSION" \
			--non-interactive \
			--no-banner \
			"$unity_project" -- \
			-batchmode -nographics -quit \
			-executeMethod StationeersModAssetBuilder.Build \
			-bundleName "$BUNDLE_NAME" \
			-outputDir "$unity_out" \
			-logFile "$unity_log" || rc=$?
	else
		"$UNITY_EDITOR" \
			-batchmode -nographics -quit \
			-projectPath "$unity_project" \
			-executeMethod StationeersModAssetBuilder.Build \
			-bundleName "$BUNDLE_NAME" \
			-outputDir "$unity_out" \
			-logFile "$unity_log" || rc=$?
	fi

	local built_bundle="$unity_out/$BUNDLE_NAME"
	if [[ "$rc" -ne 0 ]] || [[ ! -f "$built_bundle" ]]; then
		echo "Error: Unity AssetBundle build failed (exit code $rc). Log: $unity_log" >&2
		if [[ -f "$unity_log" ]]; then
			echo "--- Last 40 lines of $unity_log ---" >&2
			tail -n 40 "$unity_log" >&2
		fi
		exit 1
	fi

	local dest_bundle="$SCRIPT_DIR/Assets/$BUNDLE_NAME"
	cp "$built_bundle" "$dest_bundle.tmp"
	mv -f "$dest_bundle.tmp" "$dest_bundle"
	echo "Built AssetBundle: $dest_bundle"
}

# Locate the Stationeers install directory from Main.props or standard Steam paths.
detect_game_dir() {
	local props_dir
	props_dir="$(read_prop StationeersDirectory)"

	local candidates=()
	if [[ -n "$props_dir" ]]; then
		candidates+=("$props_dir")
	fi
	candidates+=(
		"$HOME/.local/share/Steam/steamapps/common/Stationeers"
		"$HOME/.steam/steam/steamapps/common/Stationeers"
		"$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/common/Stationeers"
		"/c/Program Files (x86)/Steam/steamapps/common/Stationeers"
	)

	local dir
	for dir in "${candidates[@]}"; do
		if [[ -d "$dir/rocketstation_Data" ]]; then
			printf '%s' "$dir"
			return 0
		fi
	done

	return 1
}

dump_game_assets() {
	local dump_script="$SCRIPT_DIR/Template/Unity/dump_assets.py"
	if [[ ! -f "$dump_script" ]]; then
		echo "Error: Asset dump script not found at $dump_script" >&2
		exit 1
	fi

	if ! command -v python3 >/dev/null 2>&1; then
		echo "Error: python3 is required for --dump." >&2
		exit 1
	fi

	if [[ -z "$GAME_DIR" ]]; then
		if ! GAME_DIR="$(detect_game_dir)"; then
			echo "Error: Could not locate the Stationeers install directory automatically." >&2
			echo "Pass --game-dir <path> or set STATIONEERS_DIR in your environment." >&2
			exit 1
		fi
	fi

	local game_data="$GAME_DIR/rocketstation_Data"
	if [[ ! -d "$game_data" ]]; then
		echo "Error: Could not find rocketstation_Data under $GAME_DIR" >&2
		exit 1
	fi

	local cmd=(
		python3 "$dump_script"
		--game-data "$game_data"
		--out "$SCRIPT_DIR/Assets/Raw"
		--query "$DUMP_QUERY"
		--type "$DUMP_TYPE"
	)
	if [[ "$NO_BLEND" == true ]]; then
		cmd+=(--no-blend)
	fi

	"${cmd[@]}"
}

if [[ -n "$DUMP_QUERY" ]]; then
	dump_game_assets
	exit 0
fi

run_test_suites() {
	local tests_dir="$SCRIPT_DIR/tests"
	local test_projects=()

	if [[ -d "$tests_dir" ]]; then
		while IFS= read -r proj; do
			test_projects+=("$proj")
		done < <(find "$tests_dir" -type f -name '*.csproj' -not -path '*/bin/*' -not -path '*/obj/*' | sort)
	fi

	if [[ ${#test_projects[@]} -eq 0 ]]; then
		if [[ "$RUN_TESTS" == "always" ]]; then
			echo "Error: No test projects (*.csproj) found under $tests_dir" >&2
			exit 1
		fi
		return 0
	fi

	local proj
	for proj in "${test_projects[@]}"; do
		echo "Running test suite $(basename "$proj") ($CONFIG)..."
		dotnet test "$proj" -c "$CONFIG"
	done
}

if [[ "$TEST_ONLY" == true ]]; then
	run_test_suites
	exit 0
fi

if [[ "$BUILD_ASSETS" == true ]]; then
	build_asset_bundle
	if [[ "$ASSETS_ONLY" == true ]]; then
		exit 0
	fi
fi

# Auto-detect Stationeers local mods directory if deploying and not explicitly provided
detect_mods_dir() {
	local candidates=(
		# Linux Steam (Proton)
		"$HOME/.local/share/Steam/steamapps/compatdata/544550/pfx/drive_c/users/steamuser/Documents/My Games/Stationeers/mods"
		"$HOME/.steam/steam/steamapps/compatdata/544550/pfx/drive_c/users/steamuser/Documents/My Games/Stationeers/mods"
		"$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/compatdata/544550/pfx/drive_c/users/steamuser/Documents/My Games/Stationeers/mods"
		# Linux native / XDG
		"$HOME/Documents/My Games/Stationeers/mods"
		"$HOME/.config/unity3d/Rocketwerkz/rocketstation/mods"
	)

	# Windows (Git Bash / MSYS2 / Cygwin)
	if [[ -n "${USERPROFILE:-}" ]]; then
		candidates+=("$USERPROFILE/Documents/My Games/Stationeers/mods")
	fi

	for dir in "${candidates[@]}"; do
		if [[ -d "$dir" ]] || [[ -d "$(dirname "$dir")" ]]; then
			printf '%s' "$dir"
			return 0
		fi
	done

	return 1
}

if [[ "$SKIP_DEPLOY" == false ]] && [[ -z "$MODS_DIR" ]]; then
	if ! MODS_DIR="$(detect_mods_dir)"; then
		echo "Error: Could not locate the Stationeers mods directory automatically." >&2
		echo "Pass --mods-dir <path>, set STATIONEERS_MODS_DIR, or pass --no-deploy." >&2
		exit 1
	fi
fi

if [[ "$SKIP_BUILD" == false ]]; then
	echo "Building $ASSEMBLY_NAME ($CONFIG)..."
	dotnet build "$CSPROJ_FILE" -c "$CONFIG"
fi

if [[ "$RUN_TESTS" == "always" ]] || { [[ "$RUN_TESTS" == "auto" ]] && [[ "$SKIP_BUILD" == false ]]; }; then
	run_test_suites
fi

if [[ "$SKIP_DEPLOY" == true ]]; then
	exit 0
fi

DLL_PATH="$SCRIPT_DIR/bin/$CONFIG/net48/$ASSEMBLY_NAME.dll"
if [[ ! -f "$DLL_PATH" ]]; then
	echo "Error: Built DLL not found at $DLL_PATH" >&2
	exit 1
fi

TARGET_DIR="$MODS_DIR/$ASSEMBLY_NAME"
mkdir -p "$TARGET_DIR"
# Atomic replace so redeploying while Stationeers is running does not corrupt Mono's mmap'd DLL inode
cp "$DLL_PATH" "$TARGET_DIR/$ASSEMBLY_NAME.dll.tmp"
mv -f "$TARGET_DIR/$ASSEMBLY_NAME.dll.tmp" "$TARGET_DIR/$ASSEMBLY_NAME.dll"

if [[ -d "$SCRIPT_DIR/About" ]]; then
	rm -rf "$TARGET_DIR/About"
	cp -r "$SCRIPT_DIR/About" "$TARGET_DIR/About"
fi

# Remove any stale loose Assets directory when AssetBundles are embedded into the DLL
rm -rf "$TARGET_DIR/Assets"

echo "Deployed $ASSEMBLY_NAME ($CONFIG) to: $TARGET_DIR"
