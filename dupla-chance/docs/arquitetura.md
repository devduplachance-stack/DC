# Arquitetura — Dupla Chance (API)

Visão geral do backend: como ele está dividido, onde ficam as regras de segurança e auditoria, e o
que ainda falta para produção. Para rodar e testar, veja o [README](../README.md).

## Monólito modular (.NET 8)

Uma única API ASP.NET Core (`src/DuplaChance.Api`), dividida em **módulos** com fronteiras
explícitas. Cada módulo é um projeto em `src/Modules/` e implementa `IModule`
(`DuplaChance.Shared/Modules/IModule.cs`):

```csharp
public interface IModule
{
    string Nome { get; }
    void RegistrarServicos(IServiceCollection services, IConfiguration config);
    void MapearEndpoints(IEndpointRouteBuilder endpoints);
}
```

O `Program.cs` só lista os módulos e chama esses dois métodos. Adicionar um módulo é uma linha ali.
Regra de fronteira: **um módulo nunca acessa o banco de outro**. Quando precisa de algo de outro módulo,
usa uma porta (interface) do `Shared` ou do `Seguranca`.

| Módulo | Responsabilidade | Banco |
|---|---|---|
| **Identidade** | cadastro de cliente, login (JWT), perfis, 2FA (TOTP, códigos de recuperação, bloqueio por tentativas), lista de clientes | `usuario`, `perfil_cliente`, `codigo_recuperacao` |
| **Carteira** | livro-caixa (saldo derivado dos lançamentos, idempotente), crédito, estado da conta (Ativa/Pendente/Bloqueada), bloqueio manual, fechamento semanal, pendências | `livro_caixa`, `conta`, `pendencia`, `fechamento_semana`, `registro_bloqueio` |
| **Orquestrador** | aceitação de aposta (odds, risco, carteira numa transação), bilhetes, liquidação | `bilhete`, `bilhete_selecao` |
| **Ingestao** | catálogo de jogos, mercados e preços (*price book* em memória); hoje alimentado por um feed simulado | — (memória) |
| **Risco** | limites configuráveis (odd máxima, valor máximo, prêmio máximo): aceitar, recusar ou descarregar | — |
| **Auditoria** | trilha imutável das ações de gestão e das automáticas | `auditoria_evento` |
| **BackOffice** | reservado (stub) | — |

## Contratos e o projeto Seguranca

**`DuplaChance.Shared` — contratos congelados.** Modelo canônico (dinheiro, ids tipados, tipos de
aposta) e as portas entre módulos: `IOddsIngestionPort`, `IRiskEvaluator`, `IWalletService`,
`IContaPort`, `IBilheteConsulta`, `IBetAcceptanceService`. Detalhes em
[contratos-modulos.md](contratos-modulos.md). **Não se altera**: módulos novos trazem as próprias
portas para outro lugar.

**`DuplaChance.Seguranca` — bloco comum de autorização**, sem dependência de nenhum módulo:

- **Constantes:** nomes das claims do token (`sub`, `email`, `perfil`, `clientId`) e os perfis
  (`Admin`, `Gerente`, `Cliente`, e `Perfis.Gestao` = Gerente ou Admin).
- **`AcessoCliente`:** as regras de acesso a dados de cliente a partir do token: `PodeAcessarCliente`
  (dono ou gestão) e `FiltroDeCliente` (o cliente só lista os próprios dados).
- **`Ator`:** quem fez a ação (id, perfil e e-mail do token), mais o `Ator.Sistema` para as ações
  automáticas.
- **Porta da auditoria:** `IRegistroAuditoria`, o modelo do evento e as ações auditadas.

Identidade (que emite o token) e os demais módulos (que o leem) usam as mesmas constantes, então não há
como divergir nos nomes.

## Banco de dados

Cada módulo com estado tem o **próprio DbContext** (`IdentidadeDbContext`, `CarteiraDbContext`,
`OrquestradorDbContext`, `AuditoriaDbContext`) e as **próprias migrações**, todas no mesmo banco
Postgres. Consequência: uma transação nunca atravessa módulos.

| Ambiente | Banco |
|---|---|
| Development | **EF InMemory** (`Banco:EmMemoria = true`): sobe sem nada instalado; os dados somem ao reiniciar |
| Development + Postgres | `Banco:EmMemoria = false` (perfil `postgres`): Postgres do `docker-compose.yml`; a API aplica as migrações no startup |
| Produção | **Postgres** (`ConnectionStrings:Postgres`), com as migrações aplicadas |
| Testes de serviço | **SQLite em memória**, um banco novo por teste |
| Testes de integração | a API inteira em Development (InMemory) |

As migrações são aditivas e **ainda não foram aplicadas** em nenhum Postgres.

## Identidade e autorização

- **Login** devolve um **JWT** (HS256, 60 min) com `sub` (usuário), `email`, `perfil` e, para
  cliente, `clientId` (a carteira). Senhas com o `PasswordHasher` do ASP.NET Core.
- **Perfis:** Admin, Gerente, Cliente. Admin e Gerente formam a "gestão".
- **Autorização por perfil:** `[Authorize(Roles = ...)]` nos endpoints. Crédito, liquidação,
  fechamento, bloqueio, quitação, lista de clientes e auditoria são só de gestão; apostar é só de
  Cliente; resetar e destravar o 2FA de alguém é só de Admin.
- **Autorização por recurso:** nas ações do cliente, o `clientId` vem **sempre do token**, nunca do
  corpo ou da rota. A aposta ignora o `clienteId` do corpo, e saldo e conta seguem a regra "dono ou
  gestão".
- **2FA (TOTP):** opcional para todos os perfis. Qualquer usuário ativa e desativa em `/seguranca`
  (desativar exige senha e código); quem ativou tem o código exigido no login.
  - **Proteções:** códigos de recuperação de uso único (só o hash no banco), bloqueio de 15 min após
    5 falhas (TOTP e recuperação somados) e o mesmo código não vale duas vezes.
  - **Segredo** cifrado no banco com o Data Protection.
- **Rate limit** por IP no login (rate limiter nativo), complementando o bloqueio por usuário.
- **Testes:** a matriz de autorização é verificada por HTTP real nos testes de integração.

## Auditoria

Trilha cronológica de **toda ação que mexe com dinheiro ou com a conta**: crédito liberado, bilhete
liquidado, conta bloqueada/desbloqueada, pendência quitada, 2FA desativado, além das automáticas
(fechamento semanal e bloqueio por pendência vencida, com o ator Sistema). Cada evento registra ação,
ator (id, perfil, e-mail), alvo (cliente/bilhete), detalhes e quando.

- **Imutável:** a entidade não tem como ser alterada, o DbContext recusa UPDATE e DELETE, e a migração
  cria um trigger no Postgres que rejeita os dois.
- **Desacoplada:** os módulos escrevem pela porta `IRegistroAuditoria` e não referenciam o módulo
  Auditoria.
- **Fora da transação da ação:** por ter banco próprio, o evento é gravado logo depois da ação. Se a
  gravação falhar, a ação não é desfeita e o evento vai para o log da aplicação como Critical.
- **O `registro_bloqueio` da Carteira continua existindo, com outro papel:** é gravado na mesma
  transação da conta e alimenta o detalhe do bloqueio atual (`GET /conta`).
- **Leitura:** `GET /api/auditoria`, só para gestão, com filtros por cliente, ação e período.

## O que falta para produção

**Persistência e infraestrutura**
- Aplicar as migrações num Postgres e rodar com `Banco:EmMemoria = false`.
- ~~Chaves do Data Protection persistentes~~: feito, tabela `data_protection_keys` da Identidade
  (com Postgres). Falta, se necessário, cifrar o key ring em repouso (`ProtectKeysWith...`).
- `Jwt:Chave` vinda de secret (a API não sobe sem ela). ~~`ForwardedHeaders` antes do rate
  limiter~~: feito (`ProxyReverso:Habilitado`, padrão fora de dev).
- Deploy (container, ambiente, observabilidade). O Redis hoje só aparece no health check.

**Jobs agendados (hoje são endpoints só de Development)**
- **Fechamento semanal** (domingo 23:59 de Brasília, todos os clientes) e **vencimento de
  pendências** (72 h) viram jobs agendados (ex.: Hangfire). Em dev, `POST /api/fechamento` e
  `/vencer-pendencias` disparam à mão; os dois já auditam com o ator Sistema.
- **Atualização de preços** vira o worker de polling da fonte real (ver "Feed de odds"); em dev,
  `POST /api/ingestao/atualizar`.
- Saldo, conta, crédito, bilhetes e liquidação manual já existem em todos os ambientes (ver README).
  A **apuração automática** pelo resultado dos jogos entra ao lado da liquidação manual do gerente.

**Feed de odds**
- Hoje o catálogo vem de um **feed simulado**. Falta ligar a fonte real (o adaptador da API-Football
  já existe em `Ingestao`), com polling, cache (Redis) e gravação/reprodução.

**Endurecimentos já anotados no código**
- **Auditoria:** o evento não é atômico com a ação. A garantia forte é uma *outbox* no banco de cada
  módulo. O trigger também não cobre `TRUNCATE`.
- **`registro_bloqueio`:** é só-inserção no código, mas não no banco (falta revogar UPDATE/DELETE).
- **2FA:** é opcional, inclusive para Admin. Se a operação real exigir 2FA para gestão, isso volta
  como regra no login. Falta também um fluxo de criar admin e gerente, com uma tela de usuários.
- **Rate limit:** é por IP, com janela fixa. Pode precisar de limite também por usuário e de
  coordenação entre instâncias.
- **Sessão:** não há refresh token nem revogação de JWT. Um token vale até expirar.
