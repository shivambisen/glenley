# Carson Gateway — build + runtime in one file so EC2 only needs Docker.
#   cd server && docker compose up -d --build

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY CarsonGateway/CarsonGateway.csproj CarsonGateway/
RUN dotnet restore CarsonGateway/CarsonGateway.csproj
COPY CarsonGateway/ CarsonGateway/
RUN dotnet publish CarsonGateway/CarsonGateway.csproj -c Release -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
EXPOSE 8080
# /data  — request log (SQLite + per-day JSONL), mounted from the host so it survives rebuilds
# /claude — the host's ~/.claude (Claude Code login), mounted read-write so token refreshes persist
VOLUME ["/data"]
ENTRYPOINT ["dotnet", "CarsonGateway.dll"]
