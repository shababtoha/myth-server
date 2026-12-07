FROM mcr.microsoft.com/dotnet/sdk:8.0
WORKDIR /src
COPY Directory.Build.props ./
COPY external/yggdrasil/Yggdrasil/Runtime/Protocol/ external/yggdrasil/Yggdrasil/Runtime/Protocol/
COPY external/yggdrasil/Directory.Build.props external/yggdrasil/Directory.Build.props
COPY src/Godwoven.Client/ src/Godwoven.Client/
COPY tools/Godwoven.Cli/ tools/Godwoven.Cli/
RUN dotnet publish tools/Godwoven.Cli/Godwoven.Cli.csproj -c Release -o /app
COPY scripts/e2e-run.sh /e2e-run.sh
RUN chmod +x /e2e-run.sh
ENTRYPOINT ["/e2e-run.sh"]
