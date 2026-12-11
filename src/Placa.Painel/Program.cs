using Placa.Painel;
using Placa.Plataforma;

// No Docker: o painel em http://localhost:8084, falando com o mainframe simulado, os externos e o CDC pela rede do Compose.
var painel = new Painel(new Enderecos(
    ZosConnect: $"http://mainframe:{Portas.ZosConnect}", Zosmf: $"http://mainframe:{Portas.Zosmf}", Gateway: $"http://mainframe:{Portas.Gateway}",
    Gestao: $"http://mainframe:{Portas.Gestao}", Externos: $"http://externos:{Portas.Externos}",
    Cdc: $"http://cdc:{Portas.Cdc}", TelaDaFila: "http://localhost:18472"), "Docker");
var app = PainelWeb.Criar(painel, "0.0.0.0");
painel.Iniciar(app.Lifetime.ApplicationStopping);
Console.WriteLine($"painel no ar: http://localhost:{Portas.Painel}");
await app.RunAsync();
