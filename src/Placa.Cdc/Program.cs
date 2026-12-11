using Placa.Cdc;
using Placa.Plataforma;

// No Docker: o CDC lê o log do "Db2" (o PostgreSQL "postgres", com wal_level=logical) e aplica na cópia (o PostgreSQL "copia").
var banco = Environment.GetEnvironmentVariable("BANCO") ?? "Host=postgres;Username=placa;Password=placa;Database=placa";
var conexaoDaCopia = Environment.GetEnvironmentVariable("COPIA") ?? "Host=copia;Username=placa;Password=placa;Database=copia";
var atraso = int.TryParse(Environment.GetEnvironmentVariable("CDC_ATRASO_MS"), out var a) ? a : 3000;
var copia = await CopiaNoPostgres.ConectarAsync(conexaoDaCopia);
var cdc = new Cdc(new LogDoPostgres(banco), copia, atraso, "PostgreSQL: decodificação lógica do WAL (test_decoding)");
var app = cdc.CriarWeb("0.0.0.0");
_ = cdc.RodarAsync(app.Lifetime.ApplicationStopping);
Console.WriteLine($"CDC no ar: a leitura do app pela cópia em :{Portas.Cdc}/app/v1/veiculos/{{placa}}; atraso de {atraso} ms");
await app.RunAsync();
