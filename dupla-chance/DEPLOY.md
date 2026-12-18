# Deploy em produção (fase de testes)

| Peça | Onde | Como |
|---|---|---|
| API (.NET 8, este repo) | Render: Web Service, runtime Docker | imagem do `Dockerfile` desta pasta (Root Directory = `dupla-chance`) |
| Front (Next.js, `dupla-chance-web`) | Vercel | build da Vercel, `NEXT_PUBLIC_API_URL` apontando para a API |
| Banco | Supabase (Postgres gerenciado) | a API conecta por `ConnectionStrings__Postgres` (pooler do Supabase, ver seção 2) |

Toda configuração é por variável de ambiente (padrão `Secao__Chave` do .NET). Nenhum segredo fica no
repositório nem na imagem: o `appsettings.Development.json` (chave JWT e usuários de dev) é removido no
build. Os nomes abaixo são as chaves reais lidas pelo código.

## 1. Render: instância única, sempre ligada

A arquitetura de hoje **exige uma instância só**, sempre ligada:

- o book de preços, os barramentos de tempo real (SSE) e o simulador ao vivo vivem **em memória**;
- o simulador ao vivo, a reconciliação da liquidação e os jobs rodam em segundo plano (`IHostedService`),
  fora de requisição, então precisam do processo rodando mesmo sem tráfego;
- as migrações rodam no startup (`APLICAR_MIGRACOES=true`), seguro só com uma instância.

Configuração obrigatória do Web Service:

- **plano pago** (o gratuito dorme sem tráfego e para os jobs em segundo plano);
- **1 instância, sem autoscaling**;
- região: a mais próxima da região do projeto Supabase (cada consulta atravessa essa distância);
- porta: não configurar. O Render injeta `PORT` e a imagem faz bind em `http://0.0.0.0:${PORT}`;
- variáveis em **Environment** do serviço (ou num Environment Group); as secretas nunca no repositório.

Streams SSE são conexões longas: se a plataforma cortar uma, o front reconecta sozinho (EventSource com
`Last-Event-ID` nos preços; backoff nos bilhetes).

**Deploy sem downtime:** o Render sobe a instância nova e só derruba a antiga quando a nova passa no health
check. Por alguns segundos as duas rodam juntas: as migrações da nova rodam com a antiga servindo (as nossas são
aditivas) e, com `Feed__OddsApiIo__WebSocket=true`, as duas abrem WS (a chave aceita 2 conexões).

Health checks (anônimos; não dependem do feed nem de autenticação):

| Rota | O que checa | Uso no Render |
|---|---|---|
| `GET /health` | o Postgres responde (as migrações já rodaram antes de a porta abrir) | conferir no primeiro deploy |
| `GET /health/live` | só que o processo responde | **Health Check Path** do serviço: queda do banco não reinicia a instância |

As migrações rodam **antes** de a API abrir a porta: o primeiro deploy demora mais para ficar saudável.

## 2. Variáveis de ambiente da API

### Obrigatórias

| Variável | Segredo? | Valor |
|---|---|---|
| `ConnectionStrings__Postgres` | **sim** | formato Npgsql (não URL). Supabase: use o **Session pooler** (Connect → Session pooler; IPv4, porta 5432): `Host=aws-0-<regiao>.pooler.supabase.com;Port=5432;Database=postgres;Username=postgres.<ref-do-projeto>;Password=<senha>;SSL Mode=Require`. A conexão direta (`db.<ref>.supabase.co`) é só IPv6; o Transaction pooler (porta 6543) não serve para as migrações e os prepared statements do EF |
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
| `PORT` | injetada pelo Render | porta do bind; não definir |
| `ProxyReverso__Habilitado` | `true` fora de dev | resolve o IP do cliente pelo `X-Forwarded-For` (middleware ForwardedHeaders; o rate limit do login usa esse IP) |
| `ProxyReverso__SaltosConfiaveis` | `1` | quantos proxies confiáveis acrescentam entrada ao `X-Forwarded-For`: **1** com o proxy do Render direto; **2** se houver outro proxy/CDN seu na frente (confira no log do primeiro login, seção 3) |
| `SimuladorAoVivo__Jogos` | `2` | quantos jogos de futebol ficam ao vivo |
| `SimuladorAoVivo__DuracaoMinSegundos` / `__DuracaoMaxSegundos` | `180` / `360` | duração de cada jogo ao vivo simulado |
| `SimuladorAoVivo__TenisDesistencia` | `false` | `true`: o próximo jogo de tênis simulado termina por desistência (demonstração) |
| `Jwt__ValidadeMinutos` | `60` | validade do token |
| `LimiteLogin__Requisicoes` / `__JanelaSegundos` | `10` / `60` | rate limit do login por IP |
| `LimiteApostas__Requisicoes` / `__JanelaSegundos` | `20` / `60` | rate limit de `POST /api/apostas` por usuário (sem usuário: por IP); acima, 429 com `Retry-After` |
| `Email__Brevo__ApiKey` | vazio | chave da API do Brevo (**secret**; nunca em arquivo nem log). Vazia: o e-mail de redefinição de senha não sai e o link vai para o log da API (só serve para teste) |
| `Email__Remetente` / `Email__NomeRemetente` | vazio / `Dupla Chance` | remetente dos e-mails; o endereço precisa estar validado no Brevo (Senders & IP) |
| `Email__BaseUrlFront` | `http://localhost:3000` | URL pública do front na Vercel (ex.: `https://<app>.vercel.app`): base do link `/redefinir-senha?token=...` |
| `Email__Brevo__KeepAliveDias` | `30` | keep-alive da chave: `GET /v3/account` ao subir e a cada N dias (não envia e-mail; loga sucesso/falha); `0` desliga |
| `RelatorioSemanal__Habilitado` | `false` | liga o relatório semanal por e-mail (números agregados: apostas, volume, GGR e margem, clientes ativos, cadastros, cashouts, pagamentos do fechamento, top ligas/jogos, exposição aberta; sem dado de cliente). Também mantém a chave do Brevo em uso (o keep-alive acima segue como reserva) |
| `RelatorioSemanal__Destinatarios` | vazio | e-mails separados por vírgula (ex.: `dono@x.com,socio@y.com`). Sem destinatário, não envia |
| `RelatorioSemanal__DiaSemana` / `RelatorioSemanal__Hora` | `Monday` / `8` | quando enviar (horário de Brasília); cobre os 7 dias até esse momento. Um envio por semana (registrado na auditoria como `RelatorioSemanalEnviado`); falha do Brevo é logada e tentada de novo de hora em hora (até 3 vezes) |
| `ApostasPopulares__JanelaHoras` | `24` | janela de apostas recentes do trilho "Apostas populares" da home |
| `ApostasPopulares__MinimoApostas` / `ApostasPopulares__Maximo` | `2` / `8` | bilhetes mínimos para uma seleção contar como popular / cartões no trilho (pouco volume: completa com o favorito do 1x2 dos jogos em destaque) |
| `ApostasPopulares__IntervaloSegundos` | `120` | recálculo do trilho (o banco só é lido aqui; a rota `/api/vitrine/populares` serve da memória) |
| `ApostasPopulares__TetoExposicaoSelecao` | `2500` | teto (R$) da exposição aberta da casa numa seleção (soma de prêmio potencial − stake dos bilhetes abertos com ela). Acima disso a seleção não entra no trilho, nem pelo fallback (o jogo cujo favorito passou do teto sai do fallback) |
| `RedefinicaoSenha__ValidadeMinutos` | `60` | validade do link de redefinição (5–60 min; uso único) |
| `LimiteEsqueciSenha__Requisicoes` / `__JanelaSegundos` | `5` / `900` | rate limit de `POST /api/identidade/esqueci-senha` por IP; acima, 429 com `Retry-After` |
| `Cashout__Habilitado` / `Cashout__Margem` | `true` / `0.06` | cashout de apostas abertas; a oferta fica `Margem` abaixo do valor justo (odds atuais de-vigadas) |
| `JogoResponsavel__EsperaAfrouxarHoras` | `24` | jogo responsável: aumentar/remover um limite do cliente só vale depois desta espera (apertar vale na hora) |
| `CacheBorda__SMaxAgeSegundos` / `__StaleWhileRevalidateSegundos` | `30` / `60` | cache na CDN da Vercel (via proxy `/borda` do front) dos GETs públicos e iguais para todos: vitrine, catálogo, busca, sugerida e `/precos` **sem jogo ao vivo**. Tudo o mais na API sai `no-store` (ao vivo, SSE, bilhete, conta, apostas, gestão). `0` desliga |
| `Liquidacao__ReconciliacaoIntervaloSegundos` | `60` | reconciliação da liquidação |
| `Liquidacao__ExternaIntervaloSegundos` | `60` | job da liquidação externa (cauda longa via `/settlements/grade`); mínimo 60 s. Só age com `Feed__Fonte=oddsapiio` + `Feed__OddsApiIo__LiquidacaoExterna=true` |
| `Liquidacao__CapturaFechamentoIntervaloSegundos` | `30` | CLV durável: a cada N s grava no Postgres (`fechamento_clv`) o fechamento (último preço pré-jogo justo) dos jogos que começaram, uma vez por seleção, sem sobrescrever; também roda no desligamento. A liquidação lê daqui (fallback: memória), então um reinício no meio do jogo não zera o CLV. Mínimo 5 s |
| `Serilog__MinimumLevel__Default` | `Information` | nível de log |
| `TheSportsDb__ApiKey` | `123` (chave pública de teste) | origem dos escudos |
| `TheOddsApi__ApiKey`, `ApiFootball__ApiKey` | — | só se `Feed__Fonte` for uma fonte real (não nesta fase) |
| `Feed__OddsApiIo__ApiKey` | — (**segredo**: env secreta no Render) | só com `Feed__Fonte=oddsapiio`. Sem ela a fonte fica dormente e o fallback cai no simulado |
| `Feed__OddsApiIo__Bookmakers` | `Bet365,Betfair Exchange` | casas pedidas (nomes exatos de `/bookmakers`; o plano limita quantas). Incluir `ON Sharp` se a conta tiver |
| `Feed__OddsApiIo__IntervaloPreJogo` | `00:05:00` | polling pré-jogo (mínimo 1 min). ~25–40 req por rodada com as 24 competições → ~300–500 req/h; plano pago: 5000/h |
| `Feed__OddsApiIo__WebSocket` | `false` | ao vivo real: UMA conexão `wss://api.odds-api.io/v3/ws` (add-on pago, 2x o preço do REST; até 2 conexões por chave — não rodar 2 réplicas com WS ligado). Pré-jogo segue no REST. O simulador ao vivo nunca roda com oddsapiio |
| `Feed__OddsApiIo__MaxIdadeOddAoVivoSegundos` | `180` | odd ao vivo mais velha que isto fecha o mercado até a próxima atualização |
| `Feed__OddsApiIo__MaxIdadeOddPreJogoMinutos` | `0` (sem teto) | pré-jogo (REST): a presença do mercado na resposta vale como preço atual (o `updatedAt` do feed é a hora da última **mudança** de preço, não uma confirmação). `> 0` impõe um teto de idade. Substitui `Feed__OddsApiIo__MaxIdadeOddMinutos` (ignorada) |
| `Feed__OddsApiIo__ReconexaoInicialSegundos` / `__ReconexaoMaximaSegundos` | `2` / `60` | backoff de reconexão do WS (429 respeita o `Retry-After`; 1013 ≥ 5 s) |
| `Feed__OddsApiIo__IntervaloMinimoConexaoSegundos` | `60` | mínimo entre duas aberturas de conexão do WS (1 nova/min; abaixo de 60 vale 60) |
| `Feed__OddsApiIo__MercadosAoVivo` | `ML,Double Chance,Both Teams To Score,Totals,Spread,European Handicap,Totals (Games),Spread (Games)` | filtro `markets` do WS: os principais do ao vivo, cruzados com os mercados ativos (vazio = todos os ativos) |
| `Feed__OddsApiIo__VarreduraAoVivoSegundos` | `300` | rebusca de placar/status por `GET /events` (score/status não têm replay) |
| `Feed__OddsApiIo__LiquidacaoExterna` | `true` | escanteios/cartões ofertados (margem exótica) e liquidados pelo `POST /settlements/grade`; `false` = nem são ofertados |
| `Feed__OddsApiIo__Props` | `false` | Player Props (NBA/NFL) — mapeáveis, desligados por padrão |
| `Precificacao__Margens__<Familia>` | ver appsettings | margem sobre a prob. justa por família (escada: `Vencedor2Vias`/`PontosGames` 7% < `Resultado3Vias`/`TotalGols`/`Handicap`/`AmbasMarcam` 8% < `Tempo` 10% < `Escanteios`/`Cartoes` 12% < `Props` 16%; `PlacarExato` 12%, `GolsDerivados` 10%; varejo = + `Precificacao__PenalidadeVarejo` 0,02; override de varejo em `Precificacao__MargensVarejo__<Familia>`); o fator global do admin vem depois, na oferta |
| `Precificacao__PenalidadeVarejo` | `0.02` | pontos a mais quando a âncora é de 1 casa só (varejo) |
| `Precificacao__MetodoDevig` | `Shin` | de-vig das casas e do exchange: `Shin` (corrige favorito-azarão), `Potencia` ou `Proporcional` (o antigo). Dupla chance (soma 2) é sempre proporcional |
| `Precificacao__CoefSkewFavoritoAzarao` | `0.015` | margem efetiva = margem do tier + coef × ln(0,5/p): p=0,5 = tier; azarão p≈0,10 ≈ +2,4 pts; favorito p≈0,9 ≈ −0,9 pt (piso: metade do tier). `0` = margem plana |
| `Feed__OddsApiIo__MercadosModelo` | `true` | futebol pré-jogo: empate anula (do 1x2), placar exato (0-0..4-4 + outro), total do time, sem sofrer gol, par/ímpar, gols exatos, faixa, margem de vitória, quais times marcam e 1º/último a marcar pelo modelo Dixon-Coles calibrado no 1x2 justo + totais .5. Liquidados pelo placar (1º/último com os dois marcando: grade). Ambas marcam / total .5 caem para o modelo quando só o varejo cotaria |
| `Feed__OddsApiIo__LinhasTotaisPreJogo` / `__LinhasHandicapPreJogo` | `1.5,2.5,3.5,4.5` / `-2,-1.5,…,2` | linhas principais do futebol pré-jogo (sem quarto); vazio = as N mais próximas (`LinhasTotais`), como ao vivo |
| `Feed__OddsApiIo__LinhasTotalTime` | `0.5,1.5,2.5` | linhas do total de gols de cada time (modelo) |
| `Feed__OddsApiIo__MercadosTempoModelo` | `true` | futebol pré-jogo: mercados de tempo e combinados pelo modelo dividido em 1º/2º tempo — 1º tempo (total, 1x2, dupla chance, ambas marcam, total por time, par/ímpar, 1º a marcar), 2º tempo (total, 1x2, par/ímpar), os dois tempos (gol em cada tempo, time marca nos dois, menos de L em cada, tempo com mais gols) e 1x2 + total. Margem do tier Tempo (10%; o 1x2 + total, gols derivados 10%). Liquidados pelo placar de cada período (`periods.p1` = intervalo + final); sem intervalo no feed, vão ao grade/gerente. O feed cotando 1x2/total do tempo com referência sharp vence o modelo |
| `Feed__OddsApiIo__FracaoGolsPrimeiroTempo` | `0.45` | fração dos gols esperados no 1º tempo quando o feed não traz `Totals HT` (com a linha, a fração é calibrada nela; faixa 0,30–0,60) |
| `Feed__OddsApiIo__LinhasTotaisTempo` | `0.5,1.5,2.5` | linhas (.5) do total de gols de cada tempo |
| `Feed__OddsApiIo__LinhasTotalTimeTempo` | `0.5,1.5` | linhas (.5) do total de cada time no 1º tempo |
| `Feed__OddsApiIo__LinhasMenosAmbosTempos` | `1.5` | linhas do "menos de L gols em cada tempo" |
| `Feed__OddsApiIo__LinhasResultadoTotal` | `1.5,2.5,3.5` | linhas do 1x2 + total combinado |
| `Precificacao__Margens__PlacarExato` / `__GolsDerivados` / `__Tempo` / `__HandicapEuropeu` | `0.12` / `0.07` / `0.08` / `0.07` | margens das famílias novas (empate anula = a do 1x2, como a DC) |
| `Feed__OddsApiIo__Referencia__LiquidezMinimaExchange` | `500` | volume casado mínimo (`orderBook.marketMatched`, £) — o `/odds/multi` sempre pede `includeOrderBook=true` para o Betfair ancorar como sharp; abaixo (ou sem o dado) cai para mediana/Bet365. `0` desliga o gate (o spread ≤ `SpreadMaximoExchange` continua) |
| `Risco__TetoRetornoPorBilhete` | `50000` | teto de pagamento: retorno possível máximo por bilhete (simples, múltipla, Criar Aposta, pernas mistas); a recusa diz o valor máximo que cabe |
| `Risco__TetoOddCombinada` | `1000` | teto de pagamento: odd combinada máxima. (múltipla e bloco same-game) |
| `Risco__OddMaximaPorSelecao` | `500` | odd máxima de uma seleção avulsa. Na grade do placar exato, célula acima dela aparece cinza ("acima do limite da casa") e não é clicável; o front lê o valor em `GET /api/risco/limites` (público). **Substitui `Risco__OddMaximaCasa`** (que limitava a odd total em 20); `Risco__PremioMaximoPorBilhete` foi unificado em `Risco__TetoRetornoPorBilhete` — se as duas variáveis antigas estiverem no Render, são ignoradas (podem ser removidas quando quiser) |
| `Vitrine__LigasPrincipais__0..N` | padrão (top-5, UCL, UEL, Brasileirão A, Libertadores, NBA, NFL, Slams + Masters ATP) | whitelist **ordenada** de `sport_key` das "Ligas populares" da home (sufixo `*` = prefixo, ex.: `tennis_atp_wimbledon*`); só aparecem as que têm jogo; as demais seguem na lista completa. Também restringe as Odds Turbinadas |
| `Vitrine__FatorOddTurbinada` | `1.15` | Odds Turbinadas (loss-leader): combo same-game long-shot de UM jogo, arquétipos alternados (favorito + over; handicap −1.5 + ambas marcam; favorito marca 2+ + over). Riscado = o preço do Criar aposta das MESMAS pernas; ofertada = esse preço × fator, sempre acima dele. `≤ 1` desliga |
| `Vitrine__TetoGenerosidadeTurbinada` | `0.05` | teto do boost: ofertada ≤ odd justa correlata (1/P) × (1 + teto). No pior caso a casa fica ~5% negativa nessas poucas ofertas. Também respeita `Risco__TetoOddCombinada` |
| `Vitrine__MaxTurbinadas` / `Vitrine__OddMinimaCombo` / `Vitrine__OddMaximaCombo` | `4` / `2.50` / `15` | quantas turbinadas (uma por jogo de destaque) e a faixa do preço do Criar aposta do combo. A "Aposta sugerida" da página do jogo usa a mesma seleção, no preço normal do Criar aposta (sem boost) |
| `Vitrine__IntervaloMinimoRecalculoSegundos` | `5` | as turbinadas e as sugeridas são pré-calculadas a cada ciclo do feed (as rotas servem do cache); com o feed ao vivo mudando sem parar, recalcula no máximo uma vez a cada N segundos (o aceite valida a versão de cada perna, então oferta velha não passa) |
| `Vitrine__AquecimentoInicialMaximoSegundos` | `120` | no startup, logo depois do seed do book, a API monta os caches da vitrine (catálogo, `/precos`, turbinadas e sugeridas) **antes de abrir a porta**: o deploy sem downtime só manda tráfego com o cache pronto e nenhum usuário paga a construção (antes, o 1º acesso levava ~26 s). Espera no máximo N s; passou, a API sobe e o aquecimento termina em segundo plano. O log "Vitrine pre-aquecida em X ms" mostra o tempo |
| `Escudos__IntervaloPreAquecimentoSegundos` / `Escudos__EsperaEntreOrigemMs` | `60` / `300` | a API só publica URL de escudo que ela **sabe** que existe (zero 404 no navegador; o resto aparece como brasão de iniciais) e serve os conhecidos da memória, sem consultar o banco a cada imagem. Um serviço em segundo plano resolve os escudos novos do book, um por vez, a cada N segundos. Logo depois de um deploy os escudos vão aparecendo aos poucos |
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
  `BilheteAutossuficiente`, `ResultadoSetsTenis`, `DesistenciaTenis`, `ClvSelecoes` e `FechamentoClv` (Orquestrador). Se o banco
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
  `IpCliente` é o IP de quem fez login, e não um IP do proxy do Render:
  - se aparecer um IP do proxy, há mais um salto confiável: aumente `ProxyReverso__SaltosConfiaveis`;
  - se aparecer um IP forjado no header, há um salto a menos: diminua.

## 4. Front (Vercel, repo `dupla-chance-web`)

| Variável | Valor |
|---|---|
| `NEXT_PUBLIC_API_URL` | URL pública da API no Render, sem barra final (ex.: `https://dupla-chance-api.onrender.com`) |

- É a única variável do front. A base da API, dos dois streams SSE e das imagens de escudo vem dela.
- É embutida no **build**: mudar a URL exige um novo deploy na Vercel.
- Depois do primeiro deploy do front, coloque a URL dele em `Frontend__Origens` da API.

## 5. Ordem do primeiro deploy

1. Crie o projeto no Supabase e anote a connection string do Session pooler. Gere a chave JWT e a senha do admin.
2. Crie o Web Service no Render (seção 1) com as variáveis da seção 2. Confira no log a aplicação das migrações e "Admin inicial ... criado".
   Confira também `GET /health` = 200.
3. Faça o deploy do front na Vercel com `NEXT_PUBLIC_API_URL` = URL da API.
4. Atualize `Frontend__Origens` da API com a URL da Vercel. Salvar a variável no Render gera um novo deploy.
5. Teste: cadastro de cliente (nasce com R$ 0), login do admin e liberação de crédito para o cliente. Confira
   também os jogos ao vivo na vitrine e o IP de cliente no log de login.
