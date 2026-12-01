FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/VyshBuild.FileAnalysis/VyshBuild.FileAnalysis.csproj src/VyshBuild.FileAnalysis/
RUN dotnet restore src/VyshBuild.FileAnalysis/VyshBuild.FileAnalysis.csproj

COPY src/VyshBuild.FileAnalysis/ src/VyshBuild.FileAnalysis/
RUN dotnet publish src/VyshBuild.FileAnalysis/VyshBuild.FileAnalysis.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8082
ENV DATA_DIR=/data
ENV FILE_STORING_URL=http://file-storing:8081
EXPOSE 8082

COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "VyshBuild.FileAnalysis.dll"]
