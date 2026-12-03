# Dupla Chance — plataforma (API)

Backend da plataforma de apostas esportivas **Dupla Chance**: cadastro e login de clientes, carteira
com livro-caixa, catálogo de odds, aceitação de apostas com controle de risco, liquidação, fechamento
semanal e o painel do gerente.

> **Fase de teste.** O projeto roda **sem dinheiro real e sem clientes reais**. Operar com dinheiro
> depende de resolução jurídica (regulação das bets). Mantenha assim.

O frontend (Next.js) fica em outro repositório, `dupla-chance-web`.

Arquitetura, módulos e o que falta para produção: [docs/arquitetura.md](docs/arquitetura.md).

## Pré-requisitos

- **.NET SDK 9.0.200 ou mais novo** para usar a solução `DuplaChance.slnx`. Os projetos têm como alvo
  `net8.0`; com só o SDK 8, rode cada projeto pelo caminho (ou gere um `.sln` com
  `create-solution.ps1` / `create-solution.sh`).
- **Docker** (opcional): `docker-compose.yml` sobe Postgres 16 e Redis 7. Hoje o dev roda com banco
  **em memória** e não precisa de nenhum dos dois.

## Como rodar em dev

```bash
dotnet run --project src/DuplaChance.Api
```

- API em `http://localhost:5080`, Swagger em `http://localhost:5080/swagger`.
- Ambiente `Development` (perfil `http` do `launchSettings.json`).
- **Banco em memória** (EF InMemory) por padrão: os dados somem a cada reinício.
- **Postgres em dev** (dados persistem no volume `dc-pgdata`):
  ```bash
  docker compose up -d --wait postgres
  dotnet run --project src/DuplaChance.Api --launch-profile postgres   # = Banco__EmMemoria=false
  ```
  Em Development com `Banco:EmMemoria = false`, a API aplica no startup as migrações pendentes dos
  4 contextos (Identidade, Auditoria, Carteira, Orquestrador); não precisa do `dotnet-ef`. Fora de
  Development ela não migra nada.
- Health check em `/health`. Sem Redis rodando, ele responde 503 (a checagem do Redis falha);
  isso não impede o resto da API.

### Usuários semeados (só em Development)

Criados no startup a partir de `Identidade:SementesDev` no `appsettings.Development.json`:

| Perfil | Login | Senha | 2FA |
|---|---|---|---|
| Admin | `admin@duplachance.dev` | `Admin@dev123` | **ativo**, segredo TOTP fixo `JBSWY3DPEHPK3PXP` |
| Gerente | `gerente@duplachance.dev` | `Gerente@dev123` | não |

Clientes não são semeados: cadastre em `POST /api/identidade/cadastro` (ou pela tela de cadastro do
front). Para testes, o CPF `529.982.247-25` é válido.

**Login do admin (2FA):** o login pede um código de 6 dígitos depois da senha. Duas formas de obter:

- cadastre o segredo `JBSWY3DPEHPK3PXP` num app autenticador (Google Authenticator, 1Password...); ou
- `GET /api/identidade/2fa/codigo-dev?login=admin@duplachance.dev` devolve o código atual.

Cada código vale **uma vez só**: para logar de novo, espere o código mudar (até 30 s).

### Endpoints que só existem em Development

Fora de Development estas rotas nem são mapeadas (respondem 404):

| Rota | Por que só em dev |
|---|---|
| `GET /api/identidade/2fa/codigo-dev` | código TOTP atual de um usuário, sem login: estritamente para testar (expor anularia o 2FA) |
| `POST /api/fechamento` | fechar a semana de um cliente (Gerente/Admin): em produção vira **job agendado** |
| `POST /api/fechamento/vencer-pendencias` | vencer pendências, com `agora` simulado (Gerente/Admin): em produção vira **job agendado** |
| `POST /api/ingestao/atualizar` | refazer a carga de preços (Gerente/Admin): em produção vira **job** de polling da fonte |

Além disso, só em Development: Swagger, a semente de usuários e dois campos de
"tempo simulado": `agora` em `POST /api/carteira/{id}/quitar-pendencia` e `liquidadoEm` em
`POST /api/bilhetes/{id}/liquidar` (fora de dev, mandar esses campos dá 400).

Saldo, conta, crédito, bilhetes e liquidação existem em **todos os ambientes**, protegidos por perfil
(crédito e liquidação: Gerente/Admin; saldo, conta e bilhetes: o próprio cliente ou a gestão).

## Configuração

| Chave | Onde | O que é |
|---|---|---|
| `Banco:EmMemoria` | `appsettings.Development.json` (`true`); ausente em produção (= `false`) | `true` = EF InMemory; `false` = Postgres de `ConnectionStrings:Postgres` |
| `ConnectionStrings:Postgres` / `:Redis` | dev: `appsettings.Development.json` (`docker-compose.yml`); produção: env | sem Redis configurado, o `/health` não o checa |
| `APLICAR_MIGRACOES` | env, só fora de Development | `true` = aplica as migrações dos 4 contextos no startup (instância única); em dev elas sempre rodam |
| `Jwt:Emissor`, `Jwt:Audiencia`, `Jwt:ValidadeMinutos` | `appsettings.json` | parâmetros do token (60 min) |
| `Jwt:Chave` | `appsettings.Development.json` | chave simétrica (≥ 32 bytes). **Em produção vem de secret** (`Jwt__Chave`), nunca de arquivo; sem ela a API não sobe |
| `LimiteLogin:Requisicoes`, `:JanelaSegundos` | `appsettings.json` (10 / 60 s) | rate limit do login por IP (429 ao exceder) |
| `Frontend:Origens` | dev: opcional (padrão `http://localhost:3000`); produção: env | origens liberadas no CORS, em todos os ambientes. Array ou lista por vírgula (`Frontend__Origens=https://a,https://b`); `*` é ignorado; sem nada fora de dev, nenhuma origem é liberada |
| `ProxyReverso:Habilitado` | env (opcional) | confia no `X-Forwarded-For`/`X-Forwarded-Proto` do proxy (só o último salto). Padrão: ligado fora de Development, desligado em dev. Ligue só se o **único** ingresso for o proxy |
| `Identidade:SementesDev` | `appsettings.Development.json` | usuários semeados |
| `Risco:*` | `appsettings.json` | limites de risco (odd máxima, valor máximo por aposta, prêmio máximo...) |

Variáveis de ambiente sobrescrevem a configuração com `__` no lugar de `:` (ex.: `Jwt__Chave`).
`.env.example` lista as chaves dos provedores de odds de teste.

## Deploy (Railway)

Imagem pelo `Dockerfile` desta pasta (multi-stage: SDK .NET 8 → `aspnet:8.0`, usuário sem
privilégio, sem o `appsettings.Development.json`). A API escuta em `0.0.0.0:$PORT` (o Railway injeta
`PORT`; fora dele, 8080).

```bash
docker build -t dupla-chance-api .
docker run -p 8080:8080 --env-file .env.producao dupla-chance-api   # teste local da imagem
```

Variáveis do serviço (nada sensível fica versionado):

| Variável | Valor |
|---|---|
| `ASPNETCORE_ENVIRONMENT` | `Production` (já é o padrão da imagem) |
| `ConnectionStrings__Postgres` | formato Npgsql (não URL), ex. com as referências do plugin Postgres: `Host=${{Postgres.PGHOST}};Port=${{Postgres.PGPORT}};Database=${{Postgres.PGDATABASE}};Username=${{Postgres.PGUSER}};Password=${{Postgres.PGPASSWORD}}` |
| `Jwt__Chave` | segredo aleatório ≥ 32 bytes (ex.: `openssl rand -base64 48`) |
| `Frontend__Origens` | URL do front, sem barra final (ex.: `https://dupla-chance-web.up.railway.app`) |
| `APLICAR_MIGRACOES` | `true` no deploy de teste (instância única) |
| `Banco__EmMemoria` | não definir (ausente = `false`) |
| `ProxyReverso__Habilitado` | não definir (fora de dev já é `true`; o proxy do Railway é o único ingresso) |

- Health check do Railway: `GET /health` (checa só o Postgres; o Redis não está ligado).
- Migrações no startup servem para **uma instância**. Com várias instâncias, desligue
  `APLICAR_MIGRACOES` e rode as migrações num job antes do deploy (ex.: `dotnet ef migrations bundle`).
- Chaves do Data Protection (cifram os segredos do 2FA) ficam na tabela `data_protection_keys` do
  Postgres, criada pelas migrações: sobrevivem a redeploys e reinícios. Com `Banco:EmMemoria = true`
  continuam no local padrão do ambiente.
- Rate limit do login por IP real do cliente: a API lê o `X-Forwarded-For` do proxy da plataforma.
- `dotnet ef database update` fora de dev precisa de `ConnectionStrings__Postgres` no ambiente (o
  `appsettings.json` não tem connection string).

## Testes

```bash
dotnet test DuplaChance.slnx
```

Ou cada projeto: `dotnet test tests/DuplaChance.Tests` e `dotnet test tests/DuplaChance.Api.Tests`.

| Projeto | Tipo | Cobre |
|---|---|---|
| `tests/DuplaChance.Tests` | serviço, SQLite em memória | regras de negócio por módulo: livro-caixa e idempotência, aceitação de aposta e risco, liquidação, fechamento semanal e pendências, bloqueio de conta, cadastro e login, 2FA (TOTP, lockout, códigos de recuperação, segredo cifrado), auditoria, regras de acesso (dono ou gestão) |
| `tests/DuplaChance.Api.Tests` | integração por HTTP real (`WebApplicationFactory`) | a matriz de autorização: 401 sem token em todos os protegidos, 403 por perfil, o `clientId` vindo sempre do token, ações do gerente e do admin, rate limit do login; e a API em **Production**: as rotas do produto existem e as de dev/job dão 404 |

Os testes de integração sobem a API em Development, com o rate limit do login folgado (todos os
logins do teste vêm do mesmo "IP"); o teste do rate limit sobe a própria API com limite baixo.

## Documentação

- [docs/arquitetura.md](docs/arquitetura.md): monólito modular, módulos, segurança, auditoria, o que falta para produção.
- [docs/especificacao-livro-caixa.md](docs/especificacao-livro-caixa.md): livro-caixa, estados da conta, fechamento semanal e pendências.
- [docs/contratos-modulos.md](docs/contratos-modulos.md): contratos congelados entre módulos (`DuplaChance.Shared`).
- [docs/especificacoes-mercados.md](docs/especificacoes-mercados.md): regras de apuração por mercado.
