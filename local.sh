#!/usr/bin/env bash
# Plano B, sem Docker: o Placa inteiro num processo só, com o Db2 e a fila em memória (precisa só do .NET 10 SDK).
# O painel abre em http://localhost:8084. Ctrl+C para parar.
set -euo pipefail
cd "$(dirname "$0")"
(sleep 8; [ "${NAO_ABRIR:-}" = 1 ] || open http://localhost:8084 2>/dev/null || true) &
exec dotnet run --project src/Placa.Local -c Release
