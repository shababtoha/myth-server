FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY external/yggdrasil/ external/yggdrasil/
COPY src/Godwoven.Persistence/ src/Godwoven.Persistence/
COPY src/Godwoven.Server/ src/Godwoven.Server/
RUN dotnet publish src/Godwoven.Server/Godwoven.Server.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
COPY external/yggdrasil/Yggdrasil/Content~ /app/external/yggdrasil/Yggdrasil/Content~
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Godwoven.Server.dll"]
