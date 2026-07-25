# Carson Gateway — build + runtime in one file so EC2 only needs Docker.
#   cd server && docker compose up -d --build

FROM node:22-bookworm-slim AS codex
RUN npm install --prefix /opt/codex @openai/codex

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY CarsonGateway/CarsonGateway.csproj CarsonGateway/
RUN dotnet restore CarsonGateway/CarsonGateway.csproj
COPY CarsonGateway/ CarsonGateway/
RUN dotnet publish CarsonGateway/CarsonGateway.csproj -c Release -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
COPY --from=codex /usr/local/bin/node /usr/local/bin/node
COPY --from=codex /opt/codex /opt/codex
RUN ln -s /opt/codex/node_modules/.bin/codex /usr/local/bin/codex \
    && mkdir -p /workspace /codex
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
ENV CODEX_HOME=/codex
ENV CODEX_WORKDIR=/workspace
EXPOSE 8080
# /data  — request log (SQLite + per-day JSONL), mounted from the host so it survives rebuilds
# /codex — the host's ~/.codex (Codex CLI login), mounted read-write so token refreshes persist
VOLUME ["/data"]
ENTRYPOINT ["dotnet", "CarsonGateway.dll"]
