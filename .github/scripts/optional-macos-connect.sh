#!/usr/bin/env bash
# Builds vestigo-connect for macOS in a separate workflow run. GitHub Actions has no queue timeout,
# so this script waits a bounded time and gives up without failing when no runner is available.
# A build that starts and then fails still fails this script.
set -euo pipefail

workflow=connect-macos.yml
artifact=vestigo-connect-osx-arm64
out=${OUT_DIR:-dist}
queue_limit=${QUEUE_LIMIT_SECONDS:-480}
build_limit=${BUILD_LIMIT_SECONDS:-720}
poll=${POLL_SECONDS:-15}
api="repos/${GITHUB_REPOSITORY}/actions"
request="${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}"
run_id=""
dispatched=false
finished=false

find_run() {
  run_id=$(gh api "$api/workflows/$workflow/runs?event=workflow_dispatch&per_page=30" \
    --jq ".workflow_runs[] | select(.display_title == \"vestigo-connect macOS $request\") | .id" | head -n 1) || run_id=""
}

cancel_run() {
  if [ -z "$run_id" ] && [ "$dispatched" = true ]; then
    find_run
  fi
  if [ -n "$run_id" ] && [ "$finished" = false ]; then
    finished=true
    gh api -X POST "$api/runs/$run_id/cancel" --silent || true
  fi
}
trap cancel_run EXIT
trap 'exit 130' INT TERM

skip() {
  echo "::warning title=macOS build skipped::$1 Continuing without $artifact."
  {
    echo "### macOS vestigo-connect skipped"
    echo "$1"
    if [ "${GITHUB_REF_TYPE:-}" = tag ]; then
      echo
      echo "To add it after the release is published:"
      echo "\`gh workflow run $workflow --ref $GITHUB_REF_NAME -f attach_to_release=true\`"
    fi
  } >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
  exit 0
}

pause() {
  # A background sleep lets the signal trap run immediately.
  sleep "$poll" &
  wait $! || true
}

if ! dispatch=$(gh api -X POST "$api/workflows/$workflow/dispatches" -H 'X-GitHub-Api-Version: 2022-11-28' \
  -f ref="$GITHUB_REF_NAME" -f "inputs[request_id]=$request" -F return_run_details=true); then
  skip "Could not start $workflow."
fi
dispatched=true
run_id=$(jq -r '.workflow_run_id // empty' <<<"$dispatch" 2>/dev/null) || run_id=""

# Fall back to finding the run by its title when the dispatch response has no run ID.
for _ in $(seq 1 12); do
  [ -n "$run_id" ] && break
  find_run
  [ -n "$run_id" ] && break
  pause
done
[ -n "$run_id" ] || skip "The $workflow run did not appear."
url="${GITHUB_SERVER_URL}/${GITHUB_REPOSITORY}/actions/runs/$run_id"
echo "Waiting for $url"

queued_at=$SECONDS
started_at=""
while true; do
  if run=$(gh api "$api/runs/$run_id") && jobs=$(gh api "$api/runs/$run_id/jobs"); then
    status=$(jq -r .status <<<"$run")
    conclusion=$(jq -r '.conclusion // ""' <<<"$run")
    if [ "$(jq -r .head_sha <<<"$run")" != "$GITHUB_SHA" ]; then
      skip "$GITHUB_REF_NAME moved to another commit before the macOS build started."
    fi
    steps=$(jq '[.jobs[].steps[]? | select(.conclusion != null and .conclusion != "skipped")] | length' <<<"$jobs")
    failed=$(jq '[.jobs[].steps[]? | select(.conclusion == "failure")] | length' <<<"$jobs")
    running=$(jq '[.jobs[] | select(.status == "in_progress" and (.runner_name // "") != "")] | length' <<<"$jobs")

    if [ "$status" = completed ]; then
      finished=true
      if [ "$conclusion" = success ]; then
        break
      fi
      if [ "$steps" -eq 0 ] && [ "$failed" -eq 0 ] && [ "$conclusion" != startup_failure ]; then
        skip "No macOS runner picked up the build ($url)."
      fi
      echo "::error::The macOS build ended with '$conclusion': $url"
      exit 1
    fi

    if [ -z "$started_at" ] && { [ "$running" -gt 0 ] || [ "$steps" -gt 0 ]; }; then
      started_at=$SECONDS
      echo "macOS build started after $((SECONDS - queued_at))s."
    fi
  else
    echo "Could not read the macOS run status; retrying."
  fi

  if [ -z "$started_at" ] && [ $((SECONDS - queued_at)) -ge "$queue_limit" ]; then
    skip "No macOS runner was available within $((queue_limit / 60)) minutes."
  fi
  if [ -n "$started_at" ] && [ $((SECONDS - started_at)) -ge "$build_limit" ]; then
    skip "The macOS build did not finish within $((build_limit / 60)) minutes."
  fi
  pause
done

mkdir -p "$out"
gh run download "$run_id" -R "$GITHUB_REPOSITORY" -n "$artifact" -D "$out"
test -s "$out/$artifact.tar.gz"
echo "built=true" >> "$GITHUB_OUTPUT"
