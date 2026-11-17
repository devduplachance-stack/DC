# Monta o arquivo de solucao .NET a partir dos projetos. Rode uma vez, na sua maquina.
dotnet new sln -n DuplaChance --force
Get-ChildItem -Recurse -Filter *.csproj -Path src,tests | ForEach-Object { dotnet sln DuplaChance.sln add $_.FullName }
Write-Host "Solucao criada. Rode: dotnet build"
