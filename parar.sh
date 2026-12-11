#!/usr/bin/env bash
# Para o Placa e apaga os contêineres e as redes (o banco e as filas voltam ao estado inicial na próxima subida).
cd "$(dirname "$0")" && docker compose down -v --remove-orphans
