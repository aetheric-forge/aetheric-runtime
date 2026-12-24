FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Institutions/ Institutions/
COPY src/Abstractions/ Abstractions/
COPY src/Services/ Services/
COPY src/Models/ Models/
COPY src/Tools/Aetheric.Campus.Mcp/*.csproj src/Tools/Aetheric.Campus.Mcp/*.cs src/Tools/Aetheric.Campus.Mcp/*.proto Tools/Aetheric.Campus.Mcp/
WORKDIR /src/Tools/Aetheric.Campus.Mcp
ENV DOTNET_PROCESSOR_COUNT=1
RUN dotnet publish -m:1 -p:UseSharedCompilation=false -c Release -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /publish .
USER $APP_UID
ENV ASPNETCORE_URLS=http://127.0.0.1:5185
ENTRYPOINT ["dotnet", "Aetheric.Campus.Mcp.dll"]
