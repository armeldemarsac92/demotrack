FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Demotrack.csproj .
RUN dotnet restore
COPY . .
RUN dotnet publish --no-restore -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
COPY Exemple Exemple
RUN mkdir /fichiers && chown $APP_UID /fichiers
USER $APP_UID
ENTRYPOINT ["dotnet", "Demotrack.dll"]
