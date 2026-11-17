#!/usr/bin/env bash
# Monta o arquivo de solucao .NET a partir dos projetos. Rode uma vez, na sua maquina.
set -euo pipefail
cd "$(dirname "$0")"
dotnet new sln -n DuplaChance --force
find src tests -name '*.csproj' -print0 | xargs -0 -I{} dotnet sln DuplaChance.sln add {}
echo "Solucao criada. Rode: dotnet build"
