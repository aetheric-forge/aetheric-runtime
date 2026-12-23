FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Aetheric.Campus.Mcp.csproj Program.cs ./
RUN dotnet publish -c Release -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /publish .
USER $APP_UID
ENV ASPNETCORE_URLS=http://127.0.0.1:5185
ENTRYPOINT ["dotnet", "Aetheric.Campus.Mcp.dll"]
