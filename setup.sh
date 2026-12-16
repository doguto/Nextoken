#!/usr/bin/env bash
# エンジンをビルドして、モデルと辞書を用意する。できたものは publish/ に置く。
#   ./setup.sh         ビルドと用意 (2 回目からは、足りないものだけ取ってくる)
#   ./setup.sh build   ビルドだけ
# Linux で用意もするときは、LLAMA_DIR に llama.cpp のライブラリの場所を入れる (README)。
set -euo pipefail
cd "$(dirname "$0")"

command -v dotnet >/dev/null || { echo ".NET SDK 10 以上が要ります: https://dotnet.microsoft.com/download" >&2; exit 1; }

case "$(uname -s)" in
  MINGW* | MSYS* | CYGWIN*) rid=win-x64 ;;
  Linux) rid=linux-x64 ;;
  *) echo "対応していない OS です: $(uname -s)" >&2; exit 1 ;;
esac

dotnet publish src/Nextoken -c Release -r "$rid" -o publish
[ "${1:-}" = build ] && exit 0

./publish/nextoken setup ${LLAMA_DIR:+--llama "$LLAMA_DIR"}
./publish/nextoken predict "お世話になっております。明日の会議は10時からです。" よろ
