# Especificacoes de apuracao dos mercados

Base para gerar o codigo com IA e para conferir na revisao. Cada mercado tem a regra de
apuracao em tabela (placar/evento -> resultado). Os testes da Semana 4 saem daqui, escritos
ANTES do codigo de cada mercado.

Resultados possiveis: `Won`, `Lost`, `Void`, `HalfWon`, `HalfLost` (handicap asiatico de 1/4).

## Futebol — tempo normal (90 min + acrescimos), salvo indicado

### Resultado final (1X2)
| Selecao | Vence quando |
|---|---|
| Mandante | gols mandante > gols visitante |
| Empate | gols iguais |
| Visitante | gols visitante > gols mandante |

### Dupla chance
| Selecao | Vence quando |
|---|---|
| 1X | mandante vence ou empate |
| 12 | mandante ou visitante vence (sem empate) |
| X2 | empate ou visitante vence |

### Empate anula aposta (DNB)
| Resultado do jogo | Apuracao |
|---|---|
| time escolhido vence | Won |
| empate | Void (devolve o valor) |
| time escolhido perde | Lost |

### Total de gols (Over/Under por linha)
| Linha | Over | Under |
|---|---|---|
| 2.5 | total >= 3 -> Won | total <= 2 -> Won |
Linha inteira (ex.: 2.0 / 3.0): total igual a linha -> Void.

### Ambas marcam (BTTS)
| Selecao | Vence quando |
|---|---|
| Sim | os dois times marcam >= 1 |
| Nao | pelo menos um time nao marca |

### Handicap asiatico (inclui 1/4 de linha)
| Linha | Regra |
|---|---|
| -0.5 | ganha se vencer por 1+; senao perde |
| -1.0 | vence por 2+ -> Won; vence por 1 -> Void; senao Lost |
| -0.75 (-0.5 / -1) | vence por 2+ -> Won; vence por 1 -> HalfWon; senao Lost |
| -0.25 (0 / -0.5) | vence -> Won; empate -> HalfLost; perde -> Lost |

### Placar exato
Won apenas no placar exato escolhido; qualquer outro -> Lost.

### Escanteios / Cartoes
Mesma logica de Over/Under e handicap, aplicada ao total de escanteios ou cartoes.

### Jogo adiado / abandonado
| Situacao | Simples | Dentro de multipla |
|---|---|---|
| adiado e nao realizado no prazo da casa | Void | selecao vira odd 1.00; bilhete segue |
| abandonado | mercados ja decididos valem; resto Void | idem |

## Basquete (NBA)
Moneyline, spread e total **incluem a prorrogacao**, salvo indicacao de mercado.

## Observacoes
- Mercados com linhas (total, handicap) tem linha principal + linhas alternativas.
- Correcao de resultado depois da apuracao: reapuracao por administrador, com estorno no
  livro-caixa, sem apagar o historico.
- Criar aposta (mesmo jogo): a odd combinada e ajustada pela correlacao; o preco vem do
  fornecedor, nao da multiplicacao das selecoes.
