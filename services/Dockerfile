FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY services/HBS.Distributed/ services/HBS.Distributed/
RUN dotnet publish services/HBS.Distributed/HBS.Distributed.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
USER app
ENTRYPOINT ["dotnet", "HBS.Distributed.dll"]
