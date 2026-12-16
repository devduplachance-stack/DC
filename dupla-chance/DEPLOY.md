# Deploy em produção (fase de testes)

| Peça | Onde | Como |
|---|---|---|
| API (.NET 8, este repo) | Google Cloud Run, região `southamerica-east1` (São Paulo) | imagem do `Dockerfile` desta pasta |
| Front (Next.js, `dupla-chance-web`) | Vercel | build da Vercel, `NEXT_PUBLIC_API_URL` apontando para a API |
| Banco | Postgres gerenciado externo em São Paulo | a API conecta por `ConnectionStrings__Postgres` |

Toda configuração é por variável de ambiente (padrão `Secao__Chave` do .NET). Nenhum segredo fica no
repositório nem na imagem: o `appsettings.Development.json` (chave JWT e usuários de dev) é removido no
build. Os nomes abaixo são as chaves reais lidas pelo código.

## 1. Cloud Run: instância única, CPU sempre alocada

A arquitetura de hoje **exige uma instância só**, sempre ligada:

- o book de preços, os barramentos de tempo real (SSE) e o simulador ao vivo vivem **em memória**;
- o simulador ao vivo, a reconciliação da liquidação e os jobs rodam em segundo plano (`IHostedService`),
  fora de requisição, então precisam de CPU mesmo sem tráfego;
- as migrações rodam no startup (`APLICAR_MIGRACOES=true`), seguro só com uma instância.

Configuração obrigatória do serviço:

- **min instances = 1 e max instances = 1**;
- **CPU sempre alocada** (`--no-cpu-throttling`, "CPU is always allocated");
- **timeout de requisição 3600 s**: os streams SSE são conexões longas. Ao fim do timeout o Cloud Run
  corta o stream e o front reconecta sozinho (EventSource com `Last-Event-ID` nos preços; backoff nos
  bilhetes);
- porta: não configurar. O Cloud Run injeta `PORT` (8080) e a imagem faz bind em `http://0.0.0.0:${PORT}`.

Health checks (anônimos; não dependem do feed nem de autenticação):

| Probe | Rota | O que checa |
|---|---|---|
| startup | `GET /health` | o Postgres responde (as migrações já rodaram antes de a porta abrir) |
| liveness | `GET /health/live` | só que o processo responde (queda do banco não reinicia a instância) |

As migrações rodam **antes** de a API abrir a porta: dê folga ao startup probe (ex.: período 10 s,
30 tentativas).

```bash
# Exemplo (ajuste projeto, repositório e nomes dos secrets do Secret Manager):
gcloud run deploy dupla-chance-api \
  --source . --region southamerica-east1 \
  --min-instances 1 --max-instances 1 --no-cpu-throttling --timeout 3600 \
  --allow-unauthenticated \
  --set-env-vars "Feed__Fonte=simulado,Feed__SimularAoVivo=true,Feed__Tenis__Habilitado=true,APLICAR_MIGRACOES=true,Frontend__Origens=https://<projeto>.vercel.app,Admin__Email=<email-do-admin>" \
  --set-secrets "ConnectionStrings__Postgres=dc-postgres:latest,Jwt__Chave=dc-jwt:latest,Admin__Senha=dc-admin-senha:latest"
```

## 2. Variáveis de ambiente da API

### Obrigatórias

| Variável | Segredo? | Valor |
|---|---|---|
| `ConnectionStrings__Postgres` | **sim** | formato Npgsql (não URL): `Host=<host>;Port=5432;Database=<db>;Username=<usuario>;Password=<senha>;SSL Mode=Require` |
| `Jwt__Chave` | **sim** | aleatória, ≥ 32 bytes (ex.: `openssl rand -base64 48`). Sem ela a API não sobe; não há default |
| `Frontend__Origens` | não | URL(s) do front, separadas por vírgula, sem barra final (ex.: `https://dupla-chance.vercel.app`). `*` é ignorado |
| `APLICAR_MIGRACOES` | não | `true`: no startup aplica **todas** as migrações pendentes dos 6 módulos (Identidade, Auditoria, Carteira, Orquestrador, Escudos, BackOffice) |
| `Feed__Fonte` | não | `simulado` (fase de testes) |
| `Feed__SimularAoVivo` | não | `true` (sempre há jogo ao vivo) |
| `Feed__Tenis__Habilitado` | não | `true` (põe o jogo de tênis simulado ao vivo) |
| `Admin__Email` | não | e-mail do admin inicial |
| `Admin__Senha` | **sim** | senha do admin inicial (≥ 8 caracteres). Sem e-mail e senha, nenhum admin é criado; não há senha padrão |

O `ASPNETCORE_ENVIRONMENT=Production` já vem na imagem.

### Opcionais

| Variável | Padrão | Para quê |
|---|---|---|
| `PORT` | injetada pelo Cloud Run | porta do bind; não definir |
| `ProxyReverso__Habilitado` | `true` fora de dev | resolve o IP do cliente pelo `X-Forwarded-For` (middleware ForwardedHeaders; o rate limit do login usa esse IP) |
| `ProxyReverso__SaltosConfiaveis` | `1` | quantos proxies confiáveis acrescentam entrada ao `X-Forwarded-For`: **1** no Cloud Run direto; **2** se houver load balancer externo na frente |
| `SimuladorAoVivo__Jogos` | `2` | quantos jogos de futebol ficam ao vivo |
| `SimuladorAoVivo__DuracaoMinSegundos` / `__DuracaoMaxSegundos` | `180` / `360` | duração de cada jogo ao vivo simulado |
| `SimuladorAoVivo__TenisDesistencia` | `false` | `true`: o próximo jogo de tênis simulado termina por desistência (demonstração) |
| `Jwt__ValidadeMinutos` | `60` | validade do token |
| `LimiteLogin__Requisicoes` / `__JanelaSegundos` | `10` / `60` | rate limit do login por IP |
| `Liquidacao__ReconciliacaoIntervaloSegundos` | `60` | reconciliação da liquidação |
| `Liquidacao__ExternaIntervaloSegundos` | `60` | job da liquidação externa (cauda longa via `/settlements/grade`); mínimo 60 s. Só age com `Feed__Fonte=oddsapiio` + `Feed__OddsApiIo__LiquidacaoExterna=true` |
| `Serilog__MinimumLevel__Default` | `Information` | nível de log |
| `TheSportsDb__ApiKey` | `123` (chave pública de teste) | origem dos escudos |
| `TheOddsApi__ApiKey`, `ApiFootball__ApiKey` | — | só se `Feed__Fonte` for uma fonte real (não nesta fase) |
| `Feed__OddsApiIo__ApiKey` | — (**segredo**: Secret Manager) | só com `Feed__Fonte=oddsapiio`. Sem ela a fonte fica dormente e o fallback cai no simulado |
| `Feed__OddsApiIo__Bookmakers` | `Bet365,Betfair Exchange` | casas pedidas (nomes exatos de `/bookmakers`; o plano limita quantas). Incluir `ON Sharp` se a conta tiver |
| `Feed__OddsApiIo__IntervaloPreJogo` | `00:05:00` | polling pré-jogo (mínimo 1 min). ~25–40 req por rodada com as 24 competições → ~300–500 req/h; plano pago: 5000/h |
| `Feed__OddsApiIo__WebSocket` | `false` | ao vivo real: UMA conexão `wss://api.odds-api.io/v3/ws` (add-on pago, 2x o preço do REST; até 2 conexões por chave — não rodar 2 réplicas com WS ligado). Pré-jogo segue no REST. O simulador ao vivo nunca roda com oddsapiio |
| `Feed__OddsApiIo__MaxIdadeOddAoVivoSegundos` | `180` | odd ao vivo mais velha que isto fecha o mercado até a próxima atualização |
| `Feed__OddsApiIo__ReconexaoInicialSegundos` / `__ReconexaoMaximaSegundos` | `2` / `60` | backoff de reconexão do WS (429 respeita o `Retry-After`; 1013 ≥ 5 s) |
| `Feed__OddsApiIo__VarreduraAoVivoSegundos` | `300` | rebusca de placar/status por `GET /events` (score/status não têm replay) |
| `Feed__OddsApiIo__LiquidacaoExterna` | `true` | escanteios/cartões ofertados (margem exótica) e liquidados pelo `POST /settlements/grade`; `false` = nem são ofertados |
| `Feed__OddsApiIo__Props` | `false` | Player Props (NBA/NFL) — mapeáveis, desligados por padrão |
| `Precificacao__Margens__<Familia>` | ver appsettings | margem sobre a prob. justa por família (`Resultado3Vias` 6%, `TotalGols` 5%, `Escanteios` 9%...); o fator global do admin vem depois, na oferta |
| `Precificacao__PenalidadeVarejo` | `0.02` | pontos a mais quando a âncora é de 1 casa só (varejo) |
| `CriarAposta__PontosMargem` | `0.03` | Bet Builder same-game: margem do combo = overround do 1x2 + estes pontos |
| `CriarAposta__OddMinima` | `1.10` | odd base mínima do combo (antes do fator global) |
| `CriarAposta__MaxPernas` | `8` | máximo de pernas por combo |
| `Feed__OddsApiIo__Referencia__Hierarquia__0..3` | `sharp`,`exchange`,`mediana`,`unica` | ordem da referência sem vig por mercado |
| `Feed__OddsApiIo__Ligas__<slug>` | — | override: slug do odds-api.io → sport_key do catálogo (ex.: `Feed__OddsApiIo__Ligas__brazil-serie-a=soccer_brazil_campeonato`), se o log avisar competição sem par |

### Não definir em produção

| Variável | Por quê |
|---|---|
| `Banco__EmMemoria` | ausente = `false` = Postgres (Npgsql). Se vier `true` em Production, a API **se recusa a subir** |
| `Banco__PermitirEmMemoriaEmProducao` | existe só para os testes de integração |

Não existe seção de config `Esportes`: o esporte sai do jogo, e o único liga/desliga é `Feed__Tenis__Habilitado`.

## 3. Comportamento em produção

- **Banco:** em Production os 6 `DbContext` usam Npgsql com `ConnectionStrings__Postgres`, e há teste que
  garante isso. Em Production a API nunca usa banco em memória.
- **Migrações:** com `APLICAR_MIGRACOES=true`, o startup aplica tudo o que estiver pendente, incluindo
  `BilheteAutossuficiente`, `ResultadoSetsTenis` e `DesistenciaTenis` (Orquestrador). Se o banco
  estiver fora, a API falha no startup com a mensagem do contexto que falhou.
- **Cadastro:** `POST /api/identidade/cadastro` é anônimo, e o cliente nasce com **saldo R$ 0**. O crédito é
  liberado só pelo gerente/admin (`POST /api/carteira/creditos`), com lançamento "CreditoLiberado" no extrato
  e registro na auditoria.
- **Admin inicial:** criado no startup se `Admin__Email` ainda não existir. Já existindo, nada muda (nem a
  senha). Os usuários fixos de dev (`SementesDev`) só existem em Development.
- **Rotas só de dev** (não existem em Production): Swagger, `/api/ingestao/atualizar`, `/simular`,
  `/encerrar`. Em produção, quem encerra os jogos simulados é o próprio simulador.
- **CORS e SSE:** só as origens de `Frontend__Origens`. Os streams (`/api/ingestao/precos/stream` e
  `/api/bilhetes/stream`, este com `Authorization` no preflight) respondem com
  `Access-Control-Allow-Origin`, `Cache-Control: no-cache, no-store` e `X-Accel-Buffering: no`, sem buffer.
- **Rate limit do login por IP do cliente:** o middleware `ForwardedHeaders` do ASP.NET Core resolve
  `RemoteIpAddress` consumindo `ProxyReverso__SaltosConfiaveis` entradas da **direita** do `X-Forwarded-For`.
  O que o cliente forjar à esquerda nunca é lido. **No primeiro deploy**, confira no log
  `Login: tentativa do IP de cliente {IpCliente} (X-Forwarded-For recebido: ...; conexao de ...)` que
  `IpCliente` é o IP de quem fez login, e não um IP do Google:
  - se aparecer um IP do Google, há mais um salto confiável: aumente `ProxyReverso__SaltosConfiaveis`;
  - se aparecer um IP forjado no header, há um salto a menos: diminua.

## 4. Front (Vercel, repo `dupla-chance-web`)

| Variável | Valor |
|---|---|
| `NEXT_PUBLIC_API_URL` | URL pública da API no Cloud Run, sem barra final (ex.: `https://dupla-chance-api-xxxxx-rj.a.run.app`) |

- É a única variável do front. A base da API, dos dois streams SSE e das imagens de escudo vem dela.
- É embutida no **build**: mudar a URL exige um novo deploy na Vercel.
- Depois do primeiro deploy do front, coloque a URL dele em `Frontend__Origens` da API.

## 5. Ordem do primeiro deploy

1. Crie o banco Postgres em São Paulo e os secrets: connection string, chave JWT e senha do admin.
2. Faça o deploy da API (seção 1). Confira no log a aplicação das migrações e "Admin inicial ... criado".
   Confira também `GET /health` = 200.
3. Faça o deploy do front na Vercel com `NEXT_PUBLIC_API_URL` = URL da API.
4. Atualize `Frontend__Origens` da API com a URL da Vercel. Isso gera uma nova revisão.
5. Teste: cadastro de cliente (nasce com R$ 0), login do admin e liberação de crédito para o cliente. Confira
   também os jogos ao vivo na vitrine e o IP de cliente no log de login.
