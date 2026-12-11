using Placa.Mainframe;
using Placa.Plataforma;

// No Docker: o mainframe simulado, com o "Db2" no PostgreSQL e a fila no RabbitMQ (no lugar do IBM MQ).
var db = await Db2NoPostgres.ConectarAsync(Environment.GetEnvironmentVariable("BANCO")
                                           ?? "Host=postgres;Username=placa;Password=placa;Database=placa");
var fila = await FilaNoRabbitMq.ConectarAsync(Environment.GetEnvironmentVariable("FILA") ?? "amqp://placa:placa@rabbitmq:5672");
var mf = Mainframe.Criar(db, fila, Environment.GetEnvironmentVariable("ECV") ?? $"http://externos:{Portas.Externos}");
var app = mf.CriarWeb("0.0.0.0");
mf.Iniciar(app.Lifetime.ApplicationStopping);
Console.WriteLine("mainframe simulado no ar: z/OS Connect :18481, z/OSMF :18482, gateway :18483, gestão :18489");
await app.RunAsync();
