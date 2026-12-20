#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CONFIG="Release"
DUMP_QUERY=""
DUMP_TYPE="all"
NO_BLEND=false
GAME_DIR="${STATIONEERS_DIR:-}"
RUN_TESTS="auto"
TEST_ONLY=false
SKIP_BUILD=false
SKIP_DEPLOY=false
MODS_DIR="${STATIONEERS_MODS_DIR:-}"

usage() {
	cat <<EOF
Usage: $(basename "$0") [options]

Build, test, and deploy the mod, or dump game assets.

Options:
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
	STATIONEERS_DIR, STATIONEERS_MODS_DIR
EOF
}

while [[ $# -gt 0 ]]; do
	case "$1" in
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

# Remove any stale loose Assets directory
rm -rf "$TARGET_DIR/Assets"

echo "Deployed $ASSEMBLY_NAME ($CONFIG) to: $TARGET_DIR"
