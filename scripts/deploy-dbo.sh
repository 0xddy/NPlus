#!/usr/bin/env bash
set -euo pipefail

repo=$(cd -- "$(dirname -- "$0")/.." && pwd -P)
container=${NETPRESS_CONTAINER:-netpress-tt5-dev-1}
site_url=${NETPRESS_SITE_URL:-http://127.0.0.1:5518}
version=${1:-1.0.0-dev.$(date +%Y%m%d%H%M%S)}
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || { echo >&2 '无效的插件版本号'; exit 1; }

stage=$(docker exec "$container" mktemp -d /var/tmp/nplus-dbo.XXXXXXXX)
trap 'docker exec "$container" rm -rf -- "$stage" >/dev/null 2>&1 || true' EXIT

COPYFILE_DISABLE=1 tar -C "$repo" --exclude='._*' --exclude='.DS_Store' --exclude=bin --exclude=obj \
  -cf - Directory.Build.props plugins/Dbo |
  docker exec -i "$container" tar -C "$stage" -xf - 2>/dev/null

docker exec -i "$container" bash -se -- "$stage" "$version" <<'BUILD'
set -euo pipefail
stage=$1
version=$2
cd "$stage"
dotnet pack plugins/Dbo/NetPress.Plugins.Dbo.csproj -c Release \
  -p:Version="$version" \
  -p:NetPressRuntimeDir=/lab/sites/tt5/runtime \
  -o "$stage/out"

nupkg="$stage/out/netpress.dbo.$version.nupkg"
test -f "$nupkg"

exec 9>/lab/sites/tt5/deploy.lock
flock -x 9
DataDirectory=/lab/sites/tt5/data Themes__Path=/lab/sites/tt5/themes \
  dotnet /lab/sites/tt5/cli/netpress.dll plugin install "$nupkg" --enable --no-audit
BUILD

asset_base="$site_url/_plugins/netpress.dbo/$version/admin"
page=$(mktemp)
trap 'rm -f "$page"; docker exec "$container" rm -rf -- "$stage" >/dev/null 2>&1 || true' EXIT

check_200() {
  local code
  code=$(curl --connect-timeout 2 --max-time 5 -s -o "$page" -w '%{http_code}' "$1") && [[ "$code" == 200 ]]
}

assets=(
  dbo.js dbo.css shared.js dialogs.js overview.js tables.js
  table-workspace.js table-schema-view.js sql-console.js sql-editor.js search.js transfer.js settings.js
  workbench.js workbench-tree.js workbench.css
)

for ((attempt = 0; attempt < 40; attempt++)); do
  if check_200 "$site_url/health" && grep -Eqx 'Healthy|Degraded' "$page"; then
    all_ok=1
    for f in "${assets[@]}"; do
      if ! check_200 "$asset_base/$f" || ! cmp -s "$page" "$repo/plugins/Dbo/wwwroot/admin/$f"; then
        all_ok=0
        break
      fi
    done
    if [[ "$all_ok" == 1 ]]; then
      api_code=$(curl --connect-timeout 2 --max-time 5 -s -o /dev/null -w '%{http_code}' "$site_url/api/netpress.dbo/v1/overview" || true)
      if [[ "$api_code" == 401 || "$api_code" == 403 || "$api_code" == 200 ]]; then
        echo "部署成功：netpress.dbo $version 已启用并通过全模块资源与 API 挂载冒烟（$site_url/admin/dbo，API HTTP ${api_code}）"
        exit 0
      fi
    fi
  fi
  sleep 0.5
done

echo >&2 "部署超时：未能从 $asset_base 验证到新版本资源"
exit 1
