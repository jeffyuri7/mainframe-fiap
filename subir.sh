#!/usr/bin/env bash
# Sobe o Placa (.NET 10) com Docker: o mainframe simulado, os externos (a ECV e o cadastro nacional), o PostgreSQL, o RabbitMQ e o painel.
# A primeira vez constrói a imagem (precisa baixar as imagens do .NET e os pacotes do NuGet: faça antes, numa rede sem bloqueio).
# NAO_ABRIR=1 ./subir.sh  →  não abre o navegador.
set -euo pipefail
cd "$(dirname "$0")"
docker info >/dev/null 2>&1 || { echo "O Docker não está rodando. Abra o Docker Desktop e tente de novo (ou use o plano B: ./local.sh)."; exit 1; }
inicio=$(date +%s)
docker compose up -d --build
echo -n "Esperando o painel e o mainframe"
for _ in $(seq 1 120); do
  if curl -fs http://localhost:8084/estado 2>/dev/null | grep -q '"tarefas"'; then echo " pronto."; break; fi
  echo -n "."; sleep 1
done
curl -fs http://localhost:8084/estado 2>/dev/null | grep -q '"tarefas"' || { echo; echo "O mainframe não respondeu. Veja: docker compose logs mainframe painel"; exit 1; }
echo "Painel: http://localhost:8084   ·   a tela do RabbitMQ: http://localhost:18472 (placa / placa)   (subiu em $(( $(date +%s) - inicio )) s)"
[ "${NAO_ABRIR:-}" = 1 ] || open http://localhost:8084 2>/dev/null || true
