# Dupla Chance — Plataforma (esqueleto, Semana 1)

Monolito modular em **.NET 8 (ASP.NET Core)**, com os modulos separados por fronteira, pronto para
voce abrir, rodar `dotnet build` e emendar no Claude Code. Front (Next.js) entra na Semana 2.

> **Importante:** projeto em **desenvolvimento e teste**, sem dinheiro real e sem clientes. A
> operacao com dinheiro real depende de resolucao juridica (MP das bets). Mantenha assim.

## Estrutura
```
src/
  DuplaChance.Api/            host web: Serilog, health checks, Swagger, registro dos modulos
  DuplaChance.Shared/         contratos CONGELADOS: modelo canonico + portas entre modulos
  Modules/
    DuplaChance.Ingestao/     adaptador da fonte de odds (API-Football de teste)
    DuplaChance.Risco/        limites configuraveis -> aceitar / recusar / descarregar
    DuplaChance.Carteira/     livro-caixa idempotente (append-only, saldo derivado)
    DuplaChance.Orquestrador/ motor de aceitacao (odds -> risco -> carteira, transacao local)
    DuplaChance.BackOffice/   telas de admin/gerente (stub)
tests/
  DuplaChance.Tests/          xUnit; padrao da tabela de apuracao
docs/
  especificacoes-mercados.md  regras de apuracao por mercado
  contratos-modulos.md        os contratos congelados
docker-compose.yml            Postgres + Redis
```

## Como rodar (na sua maquina)
Pre-requisitos: .NET 8 SDK, Docker.
```bash
cp .env.example .env            # preencha as chaves da API-Football e da OddsPapi
docker compose up -d            # sobe Postgres e Redis
./create-solution.sh            # monta DuplaChance.sln (ou create-solution.ps1 no Windows)
dotnet build
dotnet run --project src/DuplaChance.Api   # http://localhost:5080/swagger
dotnet test
```
Health check em `http://localhost:5080/health`.

## O que ja esta pronto (Semana 1)
- Esqueleto do monolito modular com os 5 modulos e as fronteiras por interface.
- Contratos congelados entre modulos (`DuplaChance.Shared`).
- Livro-caixa com idempotencia definido (entidade + indice unico da chave).
- Avaliador de risco aplicando os limites (odd max, valor max, premio max) -> descarrego.
- docker-compose (Postgres + Redis), Serilog, health checks e o padrao de teste de apuracao.
- Especificacoes de apuracao dos mercados em `docs/`.

## O que fica para as proximas semanas
- Semana 2: migracao do livro-caixa, cadastro/perfis/2FA, credito, catalogo, front Next.js.
- Semana 3: worker de ingestao (API-Football) + record/replay; motor de aceitacao na transacao.
- Semana 4: apuracao automatica (validada pelas tabelas), descarrego, fechamento semanal.

## Notas
- Versoes de pacote no `Directory.Packages.props` podem precisar de um `dotnet restore` para
  resolver a ultima minor. Ajuste se o feed NuGet indicar uma versao mais recente.
- O `ApiFootballAdapter` e a unica peca que conhece o provedor: a fonte e trocavel.
