#!/usr/bin/env bash
# Оценка на корпусе языка: сборка → (по желанию) калибровка → отчёт.
#   scripts/evaluate.sh                          — C#: отчёт на текущих весах model/weights.csharp.json
#   scripts/evaluate.sh frontend                 — фронтенд: отчёт на текущих весах model/weights.frontend.json
#   scripts/evaluate.sh frontend --calibrate     — сначала перекалибровать веса (перезапишет model/weights.<язык>.json)
#   scripts/evaluate.sh frontend --refresh       — сначала пересобрать JSON корпуса из git-репозиториев
#
# С версии 4 детектор настроен «в сомнении — ИИ» только по публичному корпусу: на корпусе людей допускается ≈ 11–14% ложных «ИИ».
# Калибровка поэтому подбирает смещение под эту долю (--target-fpr), а не под 3%, как в версии 2.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
LANG_ID="${1:-csharp}"
shift || true
REFRESH=""
CALIBRATE=""
for arg in "$@"; do
  case "$arg" in
    --refresh) REFRESH=1 ;;
    --calibrate) CALIBRATE=1 ;;
  esac
done
DOTNET="${DOTNET:-dotnet}"
"$DOTNET" build src/AiDetect.Cli -c Release -o .build -v q --nologo >/dev/null
if [ -n "$REFRESH" ]; then
  python3 scripts/rebuild_corpus.py --lang "$LANG_ID"
fi
if [ -n "$CALIBRATE" ]; then
  if [ "$LANG_ID" = "frontend" ]; then
    # Фронтенд: менее жёсткая привязка к экспертным весам, более резкая шкала.
    "$DOTNET" .build/aidetect.dll calibrate "corpus/$LANG_ID" --lang "$LANG_ID" --lambda "${LAMBDA:-2}" --target-fpr "${TARGET_FPR:-0.14}" --temperature 1.0 -o "model/weights.$LANG_ID.json" --no-color
  else
    "$DOTNET" .build/aidetect.dll calibrate "corpus/$LANG_ID" --lang "$LANG_ID" --lambda "${LAMBDA:-16}" --target-fpr "${TARGET_FPR:-0.11}" -o "model/weights.$LANG_ID.json" --no-color
  fi
  "$DOTNET" build src/AiDetect.Cli -c Release -o .build -v q --nologo >/dev/null
fi
"$DOTNET" .build/aidetect.dll eval "corpus/$LANG_ID" --lang "$LANG_ID" --no-artifacts --no-color -v
