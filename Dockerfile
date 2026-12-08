FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["ChatGPT Doc Converter/ChatGPT Doc Converter.csproj", "ChatGPT Doc Converter/"]
RUN dotnet restore "ChatGPT Doc Converter/ChatGPT Doc Converter.csproj"

COPY . .
WORKDIR "/src/ChatGPT Doc Converter"
RUN dotnet publish "ChatGPT Doc Converter.csproj" \
    --configuration Release \
    --output /app/publish \
    --no-restore \
    -p:PublishAot=false \
    -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update \
    && apt-get install -y --no-install-recommends libfontconfig1 libreoffice-writer fonts-liberation fonts-dejavu-core fonts-crosextra-carlito \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:10000
EXPOSE 10000
ENTRYPOINT ["dotnet", "ChatGPT Doc Converter.dll"]
