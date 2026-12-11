namespace Placa.Plataforma;

/// <summary>
/// O "Db2" em memória (o plano B). Imita o que a aula mostra do banco: o lock de linha que a unidade de trabalho do lote segura
/// até o commit, e a leitura da polícia que espera esse lock (com prazo). O rollback desfaz o que a unidade gravou.
/// Também guarda um log das transações confirmadas (o que o CDC lê, como no PostgreSQL ele lê o WAL): só depois que o CDC o liga.
/// </summary>
public sealed class Db2EmMemoria : IDb2, ILogDoDb2
{
    private readonly object _trava = new();
    private Dictionary<string, Veiculo> _veiculos = [];
    private List<Debito> _debitos = [];
    private readonly Dictionary<string, Multa> _multas = [];
    private readonly List<(string Placa, int Exercicio, string Protocolo)> _licenciamentos = [];
    private readonly List<Transferencia> _transferencias = [];
    private readonly Dictionary<string, int> _checkpoint = [];
    private readonly HashSet<int> _arquivos = [];
    private readonly Dictionary<string, Guid> _dono = [];      // o lock exclusivo de cada linha de veículo: quem o segura
    private long _idTransf;
    private List<TransacaoDoLog>? _log;                         // null enquanto ninguém lê o log (sem CDC, nada se acumula)
    private long _xid;

    public Db2EmMemoria() => Carregar();

    private void Carregar()
    {
        _veiculos = Massa.TodosOsVeiculos().ToDictionary(v => v.Placa);
        _debitos = Massa.TodosOsDebitos().ToList();
    }

    public Task ZerarAsync()
    {
        lock (_trava)
        {
            Carregar();
            Registrar([Mudanca.Truncar("veiculos"), Mudanca.Truncar("debitos"), .. Foto()]);
            _multas.Clear(); _licenciamentos.Clear(); _transferencias.Clear(); _checkpoint.Clear(); _arquivos.Clear(); _dono.Clear();
        }
        return Task.CompletedTask;
    }

    private static Veiculo Copia(Veiculo v) => new()
    {
        Placa = v.Placa, Renavam = v.Renavam, Proprietario = v.Proprietario, Situacao = v.Situacao,
        LicenciadoAte = v.LicenciadoAte, Pontos = v.Pontos, MultasAbertas = v.MultasAbertas,
    };

    public Task<Veiculo?> VeiculoAsync(string placa)
    {
        lock (_trava) return Task.FromResult(_veiculos.TryGetValue(placa, out var v) ? Copia(v) : null);
    }

    public Task<IReadOnlyList<Debito>> DebitosAsync(string placa)
    {
        lock (_trava) return Task.FromResult<IReadOnlyList<Debito>>(_debitos.Where(d => d.Placa == placa).ToList());
    }

    public async Task<SituacaoPolicia?> ConsultaDaPoliciaAsync(string placa, TimeSpan esperaMaximaPorLock)
    {
        var limite = DateTime.UtcNow + esperaMaximaPorLock;
        while (true)
        {
            lock (_trava)
            {
                if (!_dono.ContainsKey(placa))
                    return _veiculos.TryGetValue(placa, out var v)
                        ? new SituacaoPolicia(v.Placa, v.Situacao, v.LicenciadoAte, v.Pontos, v.MultasAbertas) : null;
            }
            if (DateTime.UtcNow > limite) throw new TimeoutDeLock(placa);
            await Task.Delay(5);
        }
    }

    public async Task LicenciarAsync(string placa, int exercicio, string protocolo)
    {
        var limite = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            lock (_trava)
            {
                if (!_dono.ContainsKey(placa))
                {
                    _licenciamentos.Add((placa, exercicio, protocolo));
                    if (_veiculos.TryGetValue(placa, out var v))
                    {
                        v.LicenciadoAte = Math.Max(v.LicenciadoAte, exercicio);
                        Registrar([Mudanca.DoVeiculo('U', v)]);
                    }
                    return;
                }
            }
            if (DateTime.UtcNow > limite) throw new TimeoutDeLock(placa);
            await Task.Delay(5);
        }
    }

    public Task NovaTransferenciaAsync(string placa, string situacao, string? laudo, string? correlId)
    {
        lock (_trava) _transferencias.Add(new Transferencia(++_idTransf, placa, situacao, laudo, correlId, DateTimeOffset.UtcNow));
        return Task.CompletedTask;
    }

    public Task<string?> ResponderTransferenciaAsync(string correlId, string situacao)
    {
        lock (_trava)
        {
            var i = _transferencias.FindIndex(t => t.CorrelId == correlId);
            if (i < 0) return Task.FromResult<string?>(null);
            var antes = _transferencias[i].Situacao;
            if (antes.StartsWith("AGUARDANDO", StringComparison.Ordinal)) _transferencias[i] = _transferencias[i] with { Situacao = situacao };
            return Task.FromResult<string?>(antes);
        }
    }

    public Task<int> ExpirarTransferenciasAsync(DateTimeOffset aguardandoDesde, string situacao)
    {
        lock (_trava)
        {
            var n = 0;
            for (var i = 0; i < _transferencias.Count; i++)
                if (_transferencias[i].Situacao.StartsWith("AGUARDANDO", StringComparison.Ordinal) && _transferencias[i].Quando < aguardandoDesde)
                {
                    _transferencias[i] = _transferencias[i] with { Situacao = situacao };
                    n++;
                }
            return Task.FromResult(n);
        }
    }

    public Task<IReadOnlyList<Transferencia>> TransferenciasAsync(int ultimas)
    {
        lock (_trava) return Task.FromResult<IReadOnlyList<Transferencia>>(_transferencias.AsEnumerable().Reverse().Take(ultimas).ToList());
    }

    // ───────────────────────── o log, para o CDC (chamar com a trava)
    private List<Mudanca> Foto() =>
        [.. _veiculos.Values.Select(v => Mudanca.DoVeiculo('I', v)), .. _debitos.Select((d, i) => Mudanca.DoDebito('I', i + 1, d))];

    private void Registrar(List<Mudanca> mudancas)
    {
        if (_log is not null && mudancas.Count > 0) _log.Add(new TransacaoDoLog(++_xid, DateTimeOffset.UtcNow, mudancas));
    }

    /// <summary>O CDC começa a ler: daqui em diante as transações confirmadas vão para o log. Devolve a foto das tabelas.</summary>
    public Task<IReadOnlyList<Mudanca>> PrepararAsync()
    {
        lock (_trava)
        {
            _log = [];
            return Task.FromResult<IReadOnlyList<Mudanca>>(Foto());
        }
    }

    public Task<IReadOnlyList<TransacaoDoLog>> LerAsync()
    {
        lock (_trava)
        {
            if (_log is null) return Task.FromResult<IReadOnlyList<TransacaoDoLog>>([]);
            var lidas = _log;
            _log = [];
            return Task.FromResult<IReadOnlyList<TransacaoDoLog>>(lidas);
        }
    }

    public Task<IUnidadeDeTrabalho> IniciarAsync() => Task.FromResult<IUnidadeDeTrabalho>(new Unidade(this));

    public Task<int?> CheckpointAsync(string job)
    {
        lock (_trava) return Task.FromResult(_checkpoint.TryGetValue(job, out var n) ? n : (int?)null);
    }

    public Task<bool> ArquivoJaProcessadoAsync(int sequencia)
    {
        lock (_trava) return Task.FromResult(_arquivos.Contains(sequencia));
    }

    public Task<ContagemDoLote> ContarAsync(string job)
    {
        lock (_trava)
            return Task.FromResult(new ContagemDoLote(_multas.Count, _multas.Values.Sum(m => m.Valor),
                _checkpoint.TryGetValue(job, out var n) ? n : null, _veiculos.Values.Count(v => v.Pontos > 0)));
    }

    /// <summary>
    /// A unidade de trabalho: o que ela grava fica visível na hora (como no Db2), mas a linha fica com o lock dela até o commit
    /// ou o rollback; quem lê com espera (a polícia) aguarda. O rollback desfaz pelo diário (a imagem de antes de cada linha).
    /// </summary>
    private sealed class Unidade(Db2EmMemoria db) : IUnidadeDeTrabalho
    {
        private readonly Guid _id = Guid.NewGuid();
        private readonly Dictionary<string, (int Pontos, decimal Multas)> _antes = [];
        private readonly List<string> _multasInseridas = [];
        private readonly Dictionary<string, int?> _checkpointAntes = [];
        private readonly List<int> _arquivosMarcados = [];
        private bool _fim;

        public Task AplicarMultasAsync(IReadOnlyList<Multa> multas)
        {
            lock (db._trava)
            {
                foreach (var m in multas)
                {
                    if (db._dono.TryGetValue(m.Placa, out var outro) && outro != _id)
                        throw new TimeoutDeLock(m.Placa);       // no plano B há um escritor só (o lote): não deve acontecer
                    db._dono[m.Placa] = _id;
                    if (!db._multas.TryAdd(m.Auto, m)) continue;
                    _multasInseridas.Add(m.Auto);
                    var v = db._veiculos[m.Placa];
                    _antes.TryAdd(m.Placa, (v.Pontos, v.MultasAbertas));
                    v.Pontos += m.Pontos;
                    v.MultasAbertas += m.Valor;
                }
            }
            return Task.CompletedTask;
        }

        public Task GravarCheckpointAsync(string job, int ultimoRegistro)
        {
            lock (db._trava)
            {
                if (!_checkpointAntes.ContainsKey(job)) _checkpointAntes[job] = db._checkpoint.TryGetValue(job, out var n) ? n : null;
                db._checkpoint[job] = ultimoRegistro;
            }
            return Task.CompletedTask;
        }

        public Task ApagarCheckpointAsync(string job)
        {
            lock (db._trava)
            {
                if (!_checkpointAntes.ContainsKey(job)) _checkpointAntes[job] = db._checkpoint.TryGetValue(job, out var n) ? n : null;
                db._checkpoint.Remove(job);
            }
            return Task.CompletedTask;
        }

        public Task MarcarArquivoAsync(int sequencia)
        {
            lock (db._trava) if (db._arquivos.Add(sequencia)) _arquivosMarcados.Add(sequencia);
            return Task.CompletedTask;
        }

        public Task CommitAsync()
        {
            lock (db._trava)
            {
                db.Registrar([.. _antes.Keys.Select(p => Mudanca.DoVeiculo('U', db._veiculos[p]))]);
                Soltar();
            }
            _fim = true;
            return Task.CompletedTask;
        }

        public Task RollbackAsync()
        {
            if (_fim) return Task.CompletedTask;
            lock (db._trava)
            {
                foreach (var (placa, (pontos, multas)) in _antes)
                {
                    db._veiculos[placa].Pontos = pontos;
                    db._veiculos[placa].MultasAbertas = multas;
                }
                foreach (var a in _multasInseridas) db._multas.Remove(a);
                foreach (var (job, n) in _checkpointAntes)
                    if (n is null) db._checkpoint.Remove(job); else db._checkpoint[job] = n.Value;
                foreach (var s in _arquivosMarcados) db._arquivos.Remove(s);
                Soltar();
            }
            _fim = true;
            return Task.CompletedTask;
        }

        private void Soltar()
        {
            foreach (var p in db._dono.Where(kv => kv.Value == _id).Select(kv => kv.Key).ToList()) db._dono.Remove(p);
        }

        public async ValueTask DisposeAsync()
        {
            if (!_fim) await RollbackAsync();
        }
    }
}
