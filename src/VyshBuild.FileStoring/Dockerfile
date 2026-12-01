FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/VyshBuild.FileStoring/VyshBuild.FileStoring.csproj src/VyshBuild.FileStoring/
RUN dotnet restore src/VyshBuild.FileStoring/VyshBuild.FileStoring.csproj

COPY src/VyshBuild.FileStoring/ src/VyshBuild.FileStoring/
RUN dotnet publish src/VyshBuild.FileStoring/VyshBuild.FileStoring.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8081
ENV DATA_DIR=/data
EXPOSE 8081

COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "VyshBuild.FileStoring.dll"]
