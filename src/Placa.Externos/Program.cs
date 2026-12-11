using Placa.Externos;
using Placa.Plataforma;

// No Docker: a ECV (a API da vistoria) e o cadastro nacional (que só conversa por mensagens, pelo RabbitMQ).
var fila = await FilaNoRabbitMq.ConectarAsync(Environment.GetEnvironmentVariable("FILA") ?? "amqp://placa:placa@rabbitmq:5672");
var ext = new Externos(fila);
var app = ext.CriarWeb("0.0.0.0");
ext.Iniciar(app.Lifetime.ApplicationStopping);
Console.WriteLine($"externos no ar: a ECV em :{Portas.Externos}; o cadastro nacional lendo {Filas.PedidoCadNac}");
await app.RunAsync();
