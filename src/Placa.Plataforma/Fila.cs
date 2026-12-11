using System.Text;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Placa.Plataforma;

/// <summary>
/// Uma mensagem com os campos do descritor do MQ que a aula usa: o MsgId, o CorrelId (na resposta, o MsgId do pedido),
/// a fila de resposta (o ReplyToQ), a expiração e a persistência.
/// </summary>
public sealed record Mensagem(string MsgId, string? CorrelId, string? ReplyTo, DateTimeOffset? ExpiraEm, bool Persistente, string Corpo)
{
    public static Mensagem Nova(string corpo, string? correlId = null, string? replyTo = null, TimeSpan? expira = null) =>
        new(Guid.NewGuid().ToString("N")[..24], correlId, replyTo, expira is null ? null : DateTimeOffset.UtcNow + expira, true, corpo);
}

/// <summary>
/// A fila do Placa: no Docker, o RabbitMQ (no lugar do IBM MQ, cuja licença de desenvolvedor não cobre o uso em aula);
/// no plano B, em memória. Os conceitos são os do MQ: a mensagem persistente, o request-reply com a fila de resposta e o
/// CorrelId, e a expiração (a mensagem vencida é descartada antes de alguém lê-la).
/// </summary>
public interface IFila
{
    Task PutAsync(string fila, Mensagem m);
    /// <summary>Consome com N leitores, cada um com uma mensagem por vez: é o ritmo do consumidor que protege a capacidade.</summary>
    Task ConsumirAsync(string fila, int leitores, Func<Mensagem, Task> tratar, CancellationToken parar);
    Task<int> ProfundidadeAsync(string fila);
    /// <summary>Quantas mensagens venceram na fila antes de alguém lê-las.</summary>
    Task<int> ExpiradasAsync();
    Task LimparAsync();
}

public sealed class FilaEmMemoria : IFila
{
    private readonly Dictionary<string, LinkedList<Mensagem>> _filas = Filas.Todas.ToDictionary(f => f, _ => new LinkedList<Mensagem>());
    private readonly Dictionary<string, SemaphoreSlim> _sinal = Filas.Todas.ToDictionary(f => f, _ => new SemaphoreSlim(0));
    private int _expiradas;

    public Task PutAsync(string fila, Mensagem m)
    {
        lock (_filas) _filas[fila].AddLast(m);
        _sinal[fila].Release();
        return Task.CompletedTask;
    }

    private Mensagem? Pegar(string fila)
    {
        lock (_filas)
        {
            var l = _filas[fila];
            while (l.First is { } no)
            {
                l.RemoveFirst();
                if (no.Value.ExpiraEm is { } e && e < DateTimeOffset.UtcNow) { _expiradas++; continue; }
                return no.Value;
            }
            return null;
        }
    }

    public Task ConsumirAsync(string fila, int leitores, Func<Mensagem, Task> tratar, CancellationToken parar)
    {
        var tarefas = Enumerable.Range(0, leitores).Select(_ => Task.Run(async () =>
        {
            while (!parar.IsCancellationRequested)
            {
                try { await _sinal[fila].WaitAsync(250, parar); } catch (OperationCanceledException) { return; }
                // o sinal pode chegar de uma mensagem que já venceu; ou várias mensagens com um sinal só: tenta até esvaziar
                while (!parar.IsCancellationRequested && Pegar(fila) is { } m)
                {
                    try { await tratar(m); } catch { /* o tratamento registra o erro; a mensagem não volta (como um backout) */ }
                }
            }
        }, parar));
        return Task.WhenAll(tarefas);
    }

    public Task<int> ProfundidadeAsync(string fila)
    {
        lock (_filas)
        {
            // as vencidas saem da contagem quando chegam à frente da fila (como no RabbitMQ)
            var l = _filas[fila];
            while (l.First is { } no && no.Value.ExpiraEm is { } e && e < DateTimeOffset.UtcNow) { l.RemoveFirst(); _expiradas++; }
            return Task.FromResult(l.Count);
        }
    }

    public Task<int> ExpiradasAsync()
    {
        lock (_filas) return Task.FromResult(_expiradas);
    }

    public Task LimparAsync()
    {
        lock (_filas)
        {
            foreach (var l in _filas.Values) l.Clear();
            _expiradas = 0;
        }
        return Task.CompletedTask;
    }
}

/// <summary>
/// A fila no RabbitMQ. A expiração é o TTL da mensagem (a propriedade expiration); a vencida vai para a fila PLACA.EXPIRADAS
/// (um dead-letter), só para o painel contar. No MQ, a vencida é descartada (e, se pedido, gera um relatório de expiração).
/// </summary>
public sealed class FilaNoRabbitMq : IFila
{
    public const string FilaDasExpiradas = "PLACA.EXPIRADAS";
    private readonly IConnection _conexao;
    private readonly IChannel _canal;
    private readonly SemaphoreSlim _uma = new(1, 1);

    private FilaNoRabbitMq(IConnection conexao, IChannel canal) => (_conexao, _canal) = (conexao, canal);

    public static async Task<FilaNoRabbitMq> ConectarAsync(string amqp)
    {
        for (var tentativa = 1; ; tentativa++)
        {
            try
            {
                var conexao = await new ConnectionFactory { Uri = new Uri(amqp) }.CreateConnectionAsync();
                var canal = await conexao.CreateChannelAsync();
                await Declarar(canal);
                return new FilaNoRabbitMq(conexao, canal);
            }
            catch when (tentativa < 60) { await Task.Delay(1000); }
        }
    }

    private static async Task Declarar(IChannel canal)
    {
        await canal.QueueDeclareAsync(FilaDasExpiradas, durable: true, exclusive: false, autoDelete: false);
        var args = new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = "",
            ["x-dead-letter-routing-key"] = FilaDasExpiradas,
        };
        foreach (var f in Filas.Todas)
            await canal.QueueDeclareAsync(f, durable: true, exclusive: false, autoDelete: false, arguments: args);
    }

    public async Task PutAsync(string fila, Mensagem m)
    {
        var p = new BasicProperties
        {
            MessageId = m.MsgId,
            CorrelationId = m.CorrelId,
            ReplyTo = m.ReplyTo,
            DeliveryMode = m.Persistente ? DeliveryModes.Persistent : DeliveryModes.Transient,
        };
        if (m.ExpiraEm is { } e)
            p.Expiration = Math.Max(1, (long)(e - DateTimeOffset.UtcNow).TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _uma.WaitAsync();
        try { await _canal.BasicPublishAsync("", fila, mandatory: false, p, Encoding.UTF8.GetBytes(m.Corpo)); }
        finally { _uma.Release(); }
    }

    public async Task ConsumirAsync(string fila, int leitores, Func<Mensagem, Task> tratar, CancellationToken parar)
    {
        for (var i = 0; i < leitores; i++)
        {
            var canal = await _conexao.CreateChannelAsync(cancellationToken: parar);
            await canal.BasicQosAsync(0, 1, false, parar);            // uma mensagem por leitor, por vez
            var consumidor = new AsyncEventingBasicConsumer(canal);
            consumidor.ReceivedAsync += async (_, ev) =>
            {
                var p = ev.BasicProperties;
                var m = new Mensagem(p.MessageId ?? "", p.CorrelationId, p.ReplyTo, null, p.DeliveryMode == DeliveryModes.Persistent,
                    Encoding.UTF8.GetString(ev.Body.Span));
                try { await tratar(m); } catch { /* o tratamento registra o erro; a mensagem não volta (como um backout) */ }
                await canal.BasicAckAsync(ev.DeliveryTag, false);
            };
            await canal.BasicConsumeAsync(fila, autoAck: false, consumidor, parar);
        }
        try { await Task.Delay(Timeout.Infinite, parar); } catch (OperationCanceledException) { }
    }

    public async Task<int> ProfundidadeAsync(string fila)
    {
        await _uma.WaitAsync();
        try { return (int)(await _canal.QueueDeclarePassiveAsync(fila)).MessageCount; }
        finally { _uma.Release(); }
    }

    public Task<int> ExpiradasAsync() => ProfundidadeAsync(FilaDasExpiradas);

    public async Task LimparAsync()
    {
        await _uma.WaitAsync();
        try
        {
            foreach (var f in Filas.Todas.Append(FilaDasExpiradas)) await _canal.QueuePurgeAsync(f);
        }
        finally { _uma.Release(); }
    }
}
