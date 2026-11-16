# Contratos congelados entre modulos (Semana 1)

Estes contratos sao a fronteira do monolito modular. Mudar qualquer assinatura custa retrabalho
em cadeia, entao sao estaveis a partir daqui. Codigo em `src/DuplaChance.Shared`.

## Modelo canonico (Domain)
- `Fixture`, `Market`, `Selection`, `Price` (com `PriceState`: Open / Suspended / Closed e `Version`).
- `Money` (decimal, reais) — dinheiro nunca e double.
- `BetSlipInput`, `BetSelectionInput`, `PlacementResult`.
- Enums: `FixtureStatus`, `BetType`, `SettlementResult`.

## Portas entre modulos (Contracts/Ports.cs)
| Porta | Quem implementa | Para que serve |
|---|---|---|
| `IOddsIngestionPort` | Ingestao | o nucleo le o preco vigente e o estado do mercado; nunca conhece o provedor |
| `IRiskEvaluator` | Risco | decide Aceitar / Recusar / Descarregar pelos limites configuraveis |
| `IWalletService` | Carteira | saldo, credito e reserva idempotente |
| `IBetAcceptanceService` | Orquestrador | coordena odds -> risco -> carteira numa transacao local |

## Regra de dependencia
Os modulos de fora (API, back-office) dependem do nucleo. O nucleo (orquestrador, carteira,
risco) NUNCA depende de quem fornece os dados: so conhece o formato canonico que a Ingestao
entrega. E isso que permite trocar a fonte de odds sem tocar no motor de apostas.

## Fonte de dados (fase de teste)
O `ApiFootballAdapter` aponta para a API-Football (plano gratis) como fonte de teste. Trocar por
um feed licenciado no futuro = trocar este adaptador, sem mexer no resto.
