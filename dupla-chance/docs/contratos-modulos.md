# Contratos entre modulos

Estes contratos sao a fronteira do monolito modular. Mudar qualquer assinatura custa retrabalho
em cadeia, entao so mudam em revisao explicita. Codigo em `src/DuplaChance.Shared`.
Congelados na Semana 1; revisados nas Semanas 3 e 4 (ver "Revisoes" no fim).

## Modelo canonico (Domain)
- `Fixture`, `Market`, `Selection`, `Price` (com `PriceState`: Open / Suspended / Closed e `Version`).
- `SelectionLink`: a relacao autoritativa selecao -> mercado -> jogo, segundo o catalogo da casa.
- `Money` (decimal, reais) — dinheiro nunca e double.
- `BetSlipInput` (com `RequestId` para idempotencia), `BetSelectionInput`, `PlacementResult`.
- Enums: `FixtureStatus`, `BetType`, `SettlementResult`.

## Portas entre modulos (Contracts/Ports.cs)
| Porta | Quem implementa | Para que serve |
|---|---|---|
| `IOddsIngestionPort` | Ingestao | preco vigente, estado do mercado e vinculo selecao -> mercado -> jogo; o nucleo nunca conhece o provedor |
| `IRiskEvaluator` | Risco | decide Aceitar / Descarregar / Recusar pelos limites configuraveis |
| `IWalletService` | Carteira | saldo, credito, reserva idempotente e credito de premio (carimbado no instante da liquidacao) |
| `IContaPort` | Carteira | se a conta pode apostar (so a Bloqueada nao pode) |
| `IBilheteConsulta` | Orquestrador | stakes abertos no corte e resultado liquidado na semana, para o fechamento |
| `IBetAcceptanceService` | Orquestrador | coordena conta -> catalogo/odds -> risco -> carteira -> bilhete |

## Regra de dependencia
Os modulos de fora (API, back-office) dependem do nucleo. O nucleo (orquestrador, carteira,
risco) NUNCA depende de quem fornece os dados: so conhece o formato canonico que a Ingestao
entrega. E isso que permite trocar a fonte de odds sem tocar no motor de apostas.

## Fonte de dados

A Ingestao mantem um price book em memoria (`PriceBook`) e o expoe pela `IOddsIngestionPort`
(`PriceBookOddsPort`). O price book e preenchido por uma fonte `IOddsFeedSource`:

- `FeedSimulado` (ativa): tres jogos do Brasileirao com 1X2, Ambas Marcam e Over/Under 2.5,
  para dev e testes, sem chave externa.
- `ApiFootballFeedSource` (stub, nao registrada): API-Football (plano gratis) como fonte de teste
  quando houver chave.

Trocar de fonte, inclusive por um feed licenciado no futuro, = registrar outra `IOddsFeedSource`,
sem mexer no price book, na porta nem no resto.

## Revisoes

- Semana 3: `BetSlipInput.RequestId`; `IContaPort`; veredito de risco com Recusar para limite duro;
  `IWalletService.CreditarPremio`.
- Semana 3 (fechamento): `IBilheteConsulta`; `CreditarPremio` recebe o instante da liquidacao.
- Semana 4: `SelectionLink` e `IOddsIngestionPort.ObterVinculo`.
