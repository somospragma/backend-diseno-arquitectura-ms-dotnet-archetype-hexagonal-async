#!/usr/bin/env bash
# Downloads the pinned BIAN Service Domain CurrentAccount contracts at a given commit of bian-official/public and
# regenerates contracts/bian/SOURCE with the sha256 of each file (profile bian, see docs/bian.md).
#
#   scripts/bian-fetch.sh <commit-sha> [release]       release defaults to 14.0.0
#
# The contract test (BianContractTests) compares these checksums with the files, so an update is always a reviewed change.
set -euo pipefail
readonly REPOSITORY="bian-official/public"
readonly COMMIT="${1:?usage: $0 <commit-sha> [release]}"
readonly RELEASE="${2:-14.0.0}"
readonly TARGET="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/contracts/bian"
readonly OPENAPI_PATH="release${RELEASE}/apis-iso20022_ext-ddd/oas3/yamls/CurrentAccount.yaml"
readonly ASYNCAPI_PATH="release${RELEASE}/apis-iso20022_ext-ddd/asyncapi-3.x/yamls/CurrentAccount.yaml"
[[ "$COMMIT" =~ ^[0-9a-f]{40}$ ]] || { echo "the commit must be a full 40 character sha" >&2; exit 2; }
sha256_of() {
  if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi
}
fetch() {
  curl --proto '=https' --tlsv1.2 --fail --silent --show-error --location "https://raw.githubusercontent.com/${REPOSITORY}/${COMMIT}/$1" --output "$2"
}
mkdir -p "$TARGET/asyncapi"
fetch "$OPENAPI_PATH" "$TARGET/CurrentAccount.yaml"
fetch "$ASYNCAPI_PATH" "$TARGET/asyncapi/CurrentAccount.yaml"
cat > "$TARGET/SOURCE" <<SOURCE
repository: https://github.com/${REPOSITORY}
license: Apache-2.0
release: ${RELEASE}
commit: ${COMMIT}
files:
  - path: ${OPENAPI_PATH}
    local: CurrentAccount.yaml
    sha256: $(sha256_of "$TARGET/CurrentAccount.yaml")
  - path: ${ASYNCAPI_PATH}
    local: asyncapi/CurrentAccount.yaml
    sha256: $(sha256_of "$TARGET/asyncapi/CurrentAccount.yaml")
SOURCE
echo "contracts/bian updated to ${COMMIT}. Review the diff, then run the tests (BianContractTests)."
