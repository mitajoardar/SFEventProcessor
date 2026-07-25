# Multi-stage build, following the .NET Worker SDK template pattern
# (base -> build -> publish -> final).
FROM mcr.microsoft.com/dotnet/runtime:10.0 AS base
USER $APP_UID
WORKDIR /app

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["EventProcessor/LoanEventProcessor.csproj", "EventProcessor/"]
RUN dotnet restore "EventProcessor/LoanEventProcessor.csproj"
COPY . .
WORKDIR "/src/EventProcessor"
RUN dotnet build "LoanEventProcessor.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "LoanEventProcessor.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "LoanEventProcessor.dll"]
