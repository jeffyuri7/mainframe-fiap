using Placa.Cdc;
using Placa.Plataforma;
using MF = Placa.Mainframe.Mainframe;
using Placa.Externos;
using Placa.Painel;

// Plano B, sem Docker: o mainframe simulado, os externos, o CDC e o painel num processo só, no localhost, com o Db2, a fila e a
// cópia de leitura em memória. As portas são as mesmas do Docker: o painel em :8084, o z/OS Connect em :18481, o z/OSMF em :18482
// e a leitura pela cópia em :18485 (para o Insomnia).
var fila = new FilaEmMemoria();
var db2 = new Db2EmMemoria();
var mf = MF.Criar(db2, fila, $"http://127.0.0.1:{Portas.Externos}");
var ext = new Externos(fila);
var atraso = int.TryParse(Environment.GetEnvironmentVariable("CDC_ATRASO_MS"), out var a) ? a : 3000;
var cdc = new Cdc(db2, new CopiaEmMemoria(), atraso, "em memória: o log do Db2 do plano B");
var painel = new Painel(new Enderecos(
    ZosConnect: $"http://127.0.0.1:{Portas.ZosConnect}", Zosmf: $"http://127.0.0.1:{Portas.Zosmf}", Gateway: $"http://127.0.0.1:{Portas.Gateway}",
    Gestao: $"http://127.0.0.1:{Portas.Gestao}", Externos: $"http://127.0.0.1:{Portas.Externos}", Cdc: $"http://127.0.0.1:{Portas.Cdc}",
    TelaDaFila: null), "plano B");
var apps = new[] { mf.CriarWeb("127.0.0.1"), ext.CriarWeb("127.0.0.1"), cdc.CriarWeb("127.0.0.1"), PainelWeb.Criar(painel, "127.0.0.1") };
using var parar = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; parar.Cancel(); };
mf.Iniciar(parar.Token);
ext.Iniciar(parar.Token);
_ = cdc.RodarAsync(parar.Token);
painel.Iniciar(parar.Token);
Console.WriteLine($"Placa, plano B (tudo em memória): o painel em http://localhost:{Portas.Painel}. Ctrl+C para parar.");
await Task.WhenAll(apps.Select(a => a.RunAsync(parar.Token)));
