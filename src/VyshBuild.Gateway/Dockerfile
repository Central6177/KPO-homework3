FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/VyshBuild.Gateway/VyshBuild.Gateway.csproj src/VyshBuild.Gateway/
RUN dotnet restore src/VyshBuild.Gateway/VyshBuild.Gateway.csproj

COPY src/VyshBuild.Gateway/ src/VyshBuild.Gateway/
RUN dotnet publish src/VyshBuild.Gateway/VyshBuild.Gateway.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080
ENV FILE_STORING_URL=http://file-storing:8081
ENV FILE_ANALYSIS_URL=http://file-analysis:8082
EXPOSE 8080

COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "VyshBuild.Gateway.dll"]
