# Conversor GP7 — serviço de gravação (C#/.NET): recebe as planilhas do app desktop em POST /ingest
# e entrega as linhas à API Central, que grava (o serviço não conecta no banco). O .env NÃO entra na imagem:
# é injetado em runtime (env_file no docker-compose).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY servidor/ConversorServidor.csproj servidor/
RUN dotnet restore servidor/ConversorServidor.csproj
COPY servidor/ servidor/
RUN dotnet publish servidor/ConversorServidor.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ENV TZ=America/Belem \
    PORTA=8000 \
    DOTNET_gcServer=0
RUN apt-get update && apt-get install -y --no-install-recommends tzdata \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8000
ENTRYPOINT ["dotnet", "ConversorServidor.dll"]
