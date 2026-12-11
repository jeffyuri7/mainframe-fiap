# O Placa em .NET 10: uma imagem só, com os quatro executáveis (o mainframe simulado, os externos, o CDC e o painel).
# O docker-compose.yml escolhe qual roda em cada contêiner. Os dois PostgreSQL e o RabbitMQ são imagens prontas.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Placa.slnx ./
COPY src/ src/
RUN dotnet publish src/Placa.Mainframe -c Release -o /app/mainframe \
 && dotnet publish src/Placa.Externos -c Release -o /app/externos \
 && dotnet publish src/Placa.Cdc -c Release -o /app/cdc \
 && dotnet publish src/Placa.Painel -c Release -o /app/painel

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app /app
ENV DOTNET_gcServer=0
