# escape=`
FROM mcr.microsoft.com/dotnet/sdk:10.0-windowsservercore-ltsc2022 AS build
WORKDIR C:\build
COPY Directory.Build.props .
COPY src src
RUN dotnet publish src\LegacyAI.Service\LegacyAI.Service.csproj -c Release -r win-x64 -o C:\out --self-contained false

FROM mcr.microsoft.com/dotnet/aspnet:10.0-windowsservercore-ltsc2022
WORKDIR C:\app
COPY --from=build C:\out .
ENV ASPNETCORE_URLS=http://+:8080 `
    LEGACYAI_STATE=C:\state `
    LEGACYAI_ALLOWED_ROOTS=C:\sources
EXPOSE 8080
# ContainerUser must already have access to the authorized host directories.
# Deployment never changes host ACLs to make a failed access check pass.
USER ContainerUser
ENTRYPOINT ["dotnet", "LegacyAI.Service.dll"]
