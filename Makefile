ROOT_DIR := $(dir $(realpath $(lastword $(MAKEFILE_LIST))))

config ?= Debug
flags ?=
comma := ,

flags_tokens := $(subst $(comma), ,$(flags))
use_local_fscript := $(filter fscript,$(flags_tokens))
use_local_sdk := $(filter fscript-sdk,$(flags_tokens))
dotnet_props := $(if $(use_local_fscript),/p:UseLocalFScript=true,) $(if $(use_local_sdk),/p:UseLocalFScriptExtensibility=true,)

# Nested MSBuild invocations in host self-builds must use the same source checkout.
ifneq ($(use_local_fscript),)
export UseLocalFScript := true
endif
ifneq ($(use_local_sdk),)
export UseLocalFScriptExtensibility := true
endif

terrabuild ?= dotnet run --project $(ROOT_DIR)src/Terrabuild -c $(config) $(dotnet_props) --
refresh ?= false
version ?= 0.0.0
engine ?= docker
self_engine ?= $(if $(use_local_fscript),host,$(engine))
self_configuration ?= $(if $(use_local_fscript),local,$(config))
self_force := $(if $(use_local_fscript),--force,)
dryrun ?= false

current_dir = $(shell pwd)


.PHONY: docs try-docs website website-build website-prepare website-whats-new test-release-notes test-release-tags


#
#  _______   ___________    ____
# |       \ |   ____\   \  /   /
# |  .--.  ||  |__   \   \/   /
# |  |  |  ||   __|   \      /
# |  '--'  ||  |____   \    /
# |_______/ |_______|   \__/
#

build: webui
	dotnet build -c $(config) $(dotnet_props) terrabuild.slnx

webui:
	cd src/Terrabuild.UI && pnpm install --force
	cd src/Terrabuild.UI && pnpm build

test: check-changelog-format test-release-changelog
	dotnet test -c $(config) $(dotnet_props) terrabuild.slnx

clean:
	-rm terrabuild-debug.*
	-rm -rf $(PWD)/.out

upgrade:
	dotnet restore $(dotnet_props) --force-evaluate

usage:
	$(terrabuild) --help
	$(terrabuild) run --help
	$(terrabuild) clear --help
	$(terrabuild) login --help

#
# .______       _______  __       _______     ___           _______. _______
# |   _  \     |   ____||  |     |   ____|   /   \         /       ||   ____|
# |  |_)  |    |  |__   |  |     |  |__     /  ^  \       |   (----`|  |__
# |      /     |   __|  |  |     |   __|   /  /_\  \       \   \    |   __|
# |  |\  \----.|  |____ |  `----.|  |____ /  _____  \  .----)   |   |  |____
# | _| `._____||_______||_______||_______/__/     \__\ |_______/    |_______|
#

publish: webui
	dotnet publish -c $(config) $(dotnet_props) -p:Version=$(version) -o $(PWD)/.out/dotnet src/Terrabuild
	dotnet pack -c $(config) $(dotnet_props) -p:Version=$(version) -o .out

publish-darwin: webui
	dotnet publish -c $(config) $(dotnet_props) -r osx-arm64 -p:PublishSingleFile=true --self-contained -p:Version=$(version) -p:IncludeNativeLibrariesForSelfExtract=true -o $(PWD)/.out/darwin/arm64 src/Terrabuild

publish-linux: webui
	dotnet publish -c $(config) $(dotnet_props) -r linux-x64 -p:PublishSingleFile=true --self-contained -p:Version=$(version) -p:IncludeNativeLibrariesForSelfExtract=true -o $(PWD)/.out/linux/x64 src/Terrabuild
	dotnet publish -c $(config) $(dotnet_props) -r linux-arm64 -p:PublishSingleFile=true --self-contained -p:Version=$(version) -p:IncludeNativeLibrariesForSelfExtract=true -o $(PWD)/.out/linux/arm64 src/Terrabuild

publish-windows: webui
	dotnet publish -c $(config) $(dotnet_props) -r win-x64 -p:PublishSingleFile=true --self-contained -p:Version=$(version) -p:IncludeNativeLibrariesForSelfExtract=true -o $(PWD)/.out/windows/x64 src/Terrabuild
	dotnet publish -c $(config) $(dotnet_props) -r win-arm64 -p:PublishSingleFile=true --self-contained -p:Version=$(version) -p:IncludeNativeLibrariesForSelfExtract=true -o $(PWD)/.out/windows/arm64 src/Terrabuild

publish-all: clean publish publish-darwin publish-linux publish-windows

docs:
	dotnet run --project tools/DocGen /p:GenerateDocumentationFile=true $(dotnet_props) -- website/site-docs/extensions --write
	cd website && node ./scripts/normalize-extension-docs.mjs

try-docs:
	dotnet run --project tools/DocGen /p:GenerateDocumentationFile=true $(dotnet_props) -- .out/try-docs

website-whats-new:
	./.github/scripts/generate-whats-new.sh "since:$$(node -p "require('./website/stable.json').tag")" CHANGELOG.md website/site-docs/whats-new.md

test-release-tags:
	node ./.github/scripts/test-release-tags.mjs
	./.github/scripts/test-release-changelog.sh

test-release-notes:
	./.github/scripts/test-generate-whats-new.sh

website-prepare: website-whats-new
	cd website && pnpm install --frozen-lockfile
	$(MAKE) docs

website: website-prepare
	cd website && TERRABUILD_WEBSITE_CURRENT_ONLY=true pnpm start

website-build: website-prepare
	./.github/scripts/prepare-versioned-docs.sh
	cd website && pnpm build

self: clean publish
	$(PWD)/.out/dotnet/terrabuild run build test dist --configuration $(self_configuration) --engine $(self_engine) $(self_force) --restore --retry --debug --log

self-ci: clean publish
	$(PWD)/.out/dotnet/terrabuild run build test dist --configuration $(self_configuration) --engine $(self_engine) $(self_force) --restore --retry --debug --log --local-only

self-logs:
	$(PWD)/.out/dotnet/terrabuild logs build test dist --configuration $(config) --debug --log --local-only

logs:
	$(terrabuild) logs build test dist --configuration $(config) --debug --log --local-only

terrabuild:
	terrabuild run build test dist --configuration $(config) --retry --debug --log --local-only


#
# .___________. _______     _______.___________.    _______.
# |           ||   ____|   /       |           |   /       |
# `---|  |----`|  |__     |   (----`---|  |----`  |   (----`
#     |  |     |   __|     \   \       |  |        \   \
#     |  |     |  |____.----)   |      |  |    .----)   |
#     |__|     |_______|_______/       |__|    |_______/
#

ui: webui
	$(terrabuild) console --no-open --port 5179

test-scaffold:
	$(terrabuild) scaffold --workspace tests/scaffold --debug --log

test-rescaffold:
	$(terrabuild) scaffold --workspace tests/scaffold --debug --force --log

test-build-scaffold:
	$(terrabuild) run build --workspace tests/scaffold --debug --retry --log

test-build-simple:
	$(terrabuild) run build --workspace tests/simple --debug --retry --log --variable secret_message=tralala

test-rebuild-simple:
	$(terrabuild) run build --workspace tests/simple --debug --retry --log

test-deploy-simple:
	$(terrabuild) run deploy --workspace tests/simple --debug --retry --log

test-build-playground:
	$(terrabuild) run build --workspace ../playground --retry --debug

test-dist-playground:
	$(terrabuild) run dist --workspace ../playground --retry --debug

test-deploy-playground:
	$(terrabuild) run deploy --workspace ../playground --retry --debug

test-circular:
	$(terrabuild) run build --workspace tests/circular --debug --log

test-cluster-layers:
	$(terrabuild) run build -w tests/cluster-layers --debug --force

test-invalid-args:
	$(terrabuild) run build -w tests/cluster-layers --force --qewdiqoudhqioeudhqi

test-build-basic:
	$(terrabuild) run build -w tests/basic --force --debug --log


#      _______..___  ___.   ______    __  ___  _______    .___________. _______     _______.___________.    _______.
#     /       ||   \/   |  /  __  \  |  |/  / |   ____|   |           ||   ____|   /       |           |   /       |
#    |   (----`|  \  /  | |  |  |  | |  '  /  |  |__      `---|  |----`|  |__     |   (----`---|  |----`  |   (----`
#     \   \    |  |\/|  | |  |  |  | |    <   |   __|         |  |     |   __|     \   \       |  |        \   \
# .----)   |   |  |  |  | |  `--'  | |  .  \  |  |____        |  |     |  |____.----)   |      |  |    .----)   |
# |_______/    |__|  |__|  \______/  |__|\__\ |_______|       |__|     |_______|_______/       |__|    |_______/

define diff_file
	@if [ "$(refresh)" = "true" ]; then \
		cp $(1)/$(2) $(1)/results/$(2); \
	fi
	diff $(1)/results/$(2) $(1)/$(2)
endef

define diff_results
	jq 'del(.results[].provenance) | del(.run.terrabuildVersion, .run.workspace, .run.startedAt, .run.endedAt, .run.durationMs) | .executions |= map((if has("lockWaitMs") then .lockWaitMs = (.lockWaitMs >= 0) else . end) | .events |= map(.event) | .attempts |= map(del(.startedOffsetMs, .durationMs)) | .operations |= map(del(.durationMs, .log)) | del(.durationMs)) | .performance.phases |= map(.name) | .performance.configurationProjects |= map(.projectId) | .performance.slowestPhases |= (map(.name) | sort) | .performance.slowestTasks |= (map({id, kind}) | sort_by(.id, .kind)) | .performance.criticalChain |= (length > 0) | .performance.fScript |= {scriptLoads, scriptCacheHits, invocations, scriptEvaluations, toFScriptConversions, fromFScriptConversions, functions: [.functions[] | {id: (.id | split("/") | last), count}]}' $(1)/terrabuild-debug.json | jq -f $(ROOT_DIR).github/scripts/normalize-smoke-cache-keys.jq > $(1)/terrabuild-debug.normalized.json
	@if [ "$(refresh)" = "true" ]; then \
		cp $(1)/terrabuild-debug.normalized.json $(1)/results/terrabuild-debug.json; \
	fi
	jq -f $(ROOT_DIR).github/scripts/normalize-smoke-cache-keys.jq $(1)/results/terrabuild-debug.json | diff - $(1)/terrabuild-debug.normalized.json
	jq -e 'all(.nodes[] | .fingerprint | select(. != null); .targetHash as $$hash | ($$hash | test("^[A-F0-9]{64}$$")) and (.cacheKey | endswith("/" + $$hash)))' $(1)/terrabuild-debug.json >/dev/null
	jq -e '.schemaVersion == 6 and .run.completeness == "complete" and (.nodes | type == "array") and (.performance.criticalChain | type == "array") and ([.performance.criticalChain[]] - [.executions[].id] | length == 0) and ([.performance.phases[].durationMs, .performance.configurationProjects[].durationMs, .executions[].lockWaitMs // 0, .executions[].durationMs // 0, .executions[].events[].offsetMs, .executions[].attempts[].startedOffsetMs, .executions[].attempts[].durationMs, .performance.fScript.scriptLoadMs, .performance.fScript.invocationMs] | all(. >= 0)) and ([.results[].message // ""] | all(contains("Task execution not yet completed") | not))' $(1)/terrabuild-debug.json >/dev/null
endef


define run_integration_test
	@printf "\n*** Running integration test %s ***\n" $(1)
	@$(terrabuild) version
	-cd $(1); rm terrabuild-debug.*
	cd $(1); GITHUB_SHA=1234 GITHUB_REF_NAME=main GITHUB_STEP_SUMMARY=terrabuild-debug.md GITHUB_REPOSITORY=magnusopera/terrabuild GITHUB_RUN_ID=42 $(terrabuild) $(2)
	$(call diff_results,$(1))
endef

smoke-test-basic:
	$(call run_integration_test, tests/basic, run build --environment dev --force --debug --parallel 2 --log --engine docker --local-only)

smoke-test-cluster-layers:
	$(call run_integration_test, tests/cluster-layers, run build --force --debug --parallel 2 --log --engine docker --local-only)

smoke-test-multirefs:
	$(call run_integration_test, tests/multirefs, run build --force --debug --parallel 2 --log --engine docker --local-only)

smoke-test-blood:
	docker build -t terrabuild-blood:0.0.30 - < tests/blood/Dockerfile
	cd tests/blood && $(terrabuild) run build test --force --engine docker --local-only --log --debug
	jq -e 'any(.nodes[]; .id == "@blood#app:build" and (.dependencies | index("@blood#shared:build") != null)) and any(.nodes[]; .id == "@blood#app:install" and (.resolvedOperations | length == 1))' tests/blood/terrabuild-debug.json
	docker run --rm -v "$(PWD)/tests/blood/app/bin:/bin-out:ro" terrabuild-blood:0.0.30 /bin-out/app

smoke-test-simple:
	$(call run_integration_test, tests/simple, run build test --force --debug --parallel 2 --log --engine docker --local-only)

smoke-indirect-target:
	$(call run_integration_test, tests/indirect-target, run build test plan apply --force --debug --parallel 1 --log --engine docker --local-only)

smoke-test-phases:
	$(call run_integration_test, tests/phases, run build --project app --force --debug --parallel 2 --log --engine docker --local-only)

smoke-test-dotnet-cache:
	dotnet test -c $(config) $(dotnet_props) src/Terrabuild.Tests/Terrabuild.Tests.fsproj --filter "TestCategory=integration" --logger "trx;LogFileName=integration.trx"

.PHONY: smoke-test-parser-cache
smoke-test-parser-cache:
	bash tests/parser-cache.sh $(terrabuild)

smoke-test-hash-dependencies:
	cd tests/hash-dependencies && $(terrabuild) run plan --force --debug --local-only
	cd tests/hash-dependencies && jq -e '[.nodes[] | select(.selected) | .target] == ["plan"] and (.nodes[] | select(.target == "plan") | .fingerprint.dependencyTargetHashes | length == 1)' terrabuild-debug.json
	cd tests/hash-dependencies && $(terrabuild) run apply --force --debug --local-only
	cd tests/hash-dependencies && jq -e '([.nodes[] | select(.selected) | .target] | sort) == ["apply","build","plan"] and (.nodes[] | select(.target == "plan") | .dependencies == []) and (.nodes[] | select(.target == "apply") | .dependencies | length == 2)' terrabuild-debug.json

smoke-tests: smoke-test-parser-cache smoke-test-hash-dependencies smoke-test-basic smoke-test-cluster-layers smoke-test-multirefs smoke-test-simple smoke-indirect-target smoke-test-phases smoke-test-dotnet-cache

release-prepare:
	./.github/scripts/release.sh "$(version)" "$(dryrun)"

.PHONY: format-changelog check-changelog-format test-release-changelog

format-changelog:
	./.github/scripts/format-changelog.sh

check-changelog-format:
	./.github/scripts/format-changelog.sh --check

test-release-changelog:
	./.github/scripts/test-release-changelog.sh
