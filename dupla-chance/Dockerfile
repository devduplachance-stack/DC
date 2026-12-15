# syntax=docker/dockerfile:1
# API Dupla Chance para producao (Google Cloud Run). Contexto de build: esta pasta (dupla-chance/).
# Toda a configuracao vem de variavel de ambiente (ver DEPLOY.md); nenhum segredo entra na imagem.
#   docker build -t dupla-chance-api .
#   docker run -p 8080:8080 --env-file .env.producao dupla-chance-api

# ---- build: SDK .NET 8 ----
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Restore em camada propria: so os .csproj e os props centrais (versoes dos pacotes).
# O SDK 8 nao le .slnx, por isso o restore/publish e direto no projeto da API.
COPY Directory.Build.props Directory.Packages.props ./
COPY src/DuplaChance.Api/DuplaChance.Api.csproj src/DuplaChance.Api/
COPY src/DuplaChance.Shared/DuplaChance.Shared.csproj src/DuplaChance.Shared/
COPY src/DuplaChance.Seguranca/DuplaChance.Seguranca.csproj src/DuplaChance.Seguranca/
COPY src/Modules/DuplaChance.Auditoria/DuplaChance.Auditoria.csproj src/Modules/DuplaChance.Auditoria/
COPY src/Modules/DuplaChance.BackOffice/DuplaChance.BackOffice.csproj src/Modules/DuplaChance.BackOffice/
COPY src/Modules/DuplaChance.Carteira/DuplaChance.Carteira.csproj src/Modules/DuplaChance.Carteira/
COPY src/Modules/DuplaChance.Identidade/DuplaChance.Identidade.csproj src/Modules/DuplaChance.Identidade/
COPY src/Modules/DuplaChance.Ingestao/DuplaChance.Ingestao.csproj src/Modules/DuplaChance.Ingestao/
COPY src/Modules/DuplaChance.Orquestrador/DuplaChance.Orquestrador.csproj src/Modules/DuplaChance.Orquestrador/
COPY src/Modules/DuplaChance.Risco/DuplaChance.Risco.csproj src/Modules/DuplaChance.Risco/
RUN dotnet restore src/DuplaChance.Api/DuplaChance.Api.csproj

COPY src/ src/
# O appsettings.Development.json (chave JWT e usuarios de dev) nao vai para a imagem de producao.
RUN dotnet publish src/DuplaChance.Api/DuplaChance.Api.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false \
    && rm -f /app/publish/appsettings.Development.json

# ---- runtime: ASP.NET Core 8 ----
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true

# Usuario sem privilegio que ja vem na imagem aspnet:8.0.
USER $APP_UID

# O Cloud Run injeta PORT (8080 por padrao); a porta NAO e fixa: o bind e em http://0.0.0.0:${PORT}.
# Sem PORT (docker run local), 8080. O --urls vence o ASPNETCORE_HTTP_PORTS da imagem base.
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "exec dotnet DuplaChance.Api.dll --urls \"http://0.0.0.0:${PORT:-8080}\""]
