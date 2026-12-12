FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/SeatHold.Core/SeatHold.Core.csproj src/SeatHold.Core/
COPY src/SeatHold.InMemory/SeatHold.InMemory.csproj src/SeatHold.InMemory/
COPY src/SeatHold.DynamoDb/SeatHold.DynamoDb.csproj src/SeatHold.DynamoDb/
COPY src/SeatHold.Api/SeatHold.Api.csproj src/SeatHold.Api/
RUN dotnet restore src/SeatHold.Api/SeatHold.Api.csproj
COPY src/ src/
RUN dotnet publish src/SeatHold.Api/SeatHold.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "SeatHold.Api.dll"]
