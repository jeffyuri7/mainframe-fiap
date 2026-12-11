using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Placa.Plataforma;

namespace Placa.Mainframe;

/// <summary>Um data set sequencial: registros de tamanho fixo (RECFM=FB), aqui guardados como texto.</summary>
public sealed class DataSet
{
    public required string Nome { get; init; }
    public string Dsorg { get; init; } = "PS";
    public string Recfm { get; init; } = "FB";
    public int Lrecl { get; init; } = 80;
    public int Blksize { get; init; } = 27920;
    public string Volser { get; init; } = "PLC001";
    public List<string> Registros { get; set; } = [];
    public DateTime Criado { get; init; } = DateTime.Now;
}

/// <summary>Uma saída do job no spool (JESMSGLG, JESJCL, JESYSMSG e o SYSPRINT de cada passo).</summary>
public sealed class SaidaDoSpool
{
    public required int Id { get; init; }
    public required string DdName { get; init; }
    public required string StepName { get; init; }
    public string? ProcStep { get; init; }
    public List<string> Registros { get; } = [];
}

public sealed class Passo
{
    public required string Nome { get; init; }
    public required string Programa { get; init; }
    public string Parm { get; init; } = "";
    public bool CondRcMaiorQue4 { get; init; }        // COND=(4,LT): não roda se algum passo anterior deu RC maior que 4
    public Dictionary<string, string> Dds { get; } = [];
}

public sealed class Job
{
    public required string Nome { get; init; }
    public required string Id { get; init; }
    public required string Owner { get; init; }
    public required string Jcl { get; init; }
    public string? Restart { get; init; }
    public required List<Passo> Passos { get; init; }
    public string Status { get; set; } = "INPUT";       // INPUT → ACTIVE → OUTPUT
    public string? Retcode { get; set; }                 // "CC 0000", "CC 0008", "ABEND SB37", "JCL ERROR"
    public string? PassoAtual { get; set; }
    public List<SaidaDoSpool> Spool { get; } = [];
    public string Correlator => $"J{Id[3..]}PLACA...{Id.GetHashCode() & 0xFFFF:X4}";
}

/// <summary>O relógio do lote: a hora "simulada" da madrugada, que anda conforme o lote processa os registros.</summary>
public sealed class RelogioDoLote
{
    public TimeSpan Hora { get; set; } = TimeSpan.FromHours(1);
    public TimeSpan Limite { get; } = TimeSpan.FromHours(6);
    public string Texto => $"{(int)Hora.TotalHours:00}:{Hora.Minutes:00}";
}

/// <summary>
/// O JES simulado: guarda os data sets, recebe o JCL, roda os passos em ordem e escreve o spool. Os programas do lote são os do
/// arquivo ProgramasDoLote.cs. O JCL entendido aqui é pequeno: o cartão JOB (com RESTART=), os EXEC PGM= (com PARM= e COND=(4,LT))
/// e os DD DSN= / SYSOUT=.
/// </summary>
public sealed class Jes(ProgramasDoLote programas)
{
    private readonly Dictionary<string, DataSet> _dataSets = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Job> _jobs = [];
    private int _proximo = 101;
    public RelogioDoLote Relogio { get; private set; } = new();
    public Job? Ultimo { get; private set; }

    public void Zerar()
    {
        lock (_jobs)
        {
            _dataSets.Clear();
            _jobs.Clear();
            _proximo = 101;
            Relogio = new RelogioDoLote();
            Ultimo = null;
        }
    }

    public DataSet? DataSetDe(string nome)
    {
        lock (_jobs) return _dataSets.GetValueOrDefault(nome);
    }

    public IReadOnlyList<DataSet> DataSets(string? prefixo)
    {
        var p = (prefixo ?? "*").TrimEnd('*').TrimEnd('.');
        lock (_jobs) return _dataSets.Values.Where(d => d.Nome.StartsWith(p, StringComparison.OrdinalIgnoreCase)).OrderBy(d => d.Nome).ToList();
    }

    public bool Criar(DataSet ds)
    {
        lock (_jobs) return _dataSets.TryAdd(ds.Nome, ds);
    }

    public bool Apagar(string nome)
    {
        lock (_jobs) return _dataSets.Remove(nome);
    }

    public IReadOnlyList<Job> Jobs(string? prefixo)
    {
        var p = (prefixo ?? "*").TrimEnd('*');
        lock (_jobs) return _jobs.Where(j => j.Nome.StartsWith(p, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public Job? JobDe(string nome, string id)
    {
        lock (_jobs) return _jobs.FirstOrDefault(j => j.Id == id && string.Equals(j.Nome, nome, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly Regex CartaoJob = new(@"^//(\S+)\s+JOB\b(.*)$");
    private static readonly Regex CartaoExec = new(@"^//(\S+)\s+EXEC\s+PGM=([A-Z0-9#@$]+)(.*)$");
    private static readonly Regex CartaoDd = new(@"^//(\S+)\s+DD\s+(.*)$");

    /// <summary>Recebe o JCL (o "submit"): devolve o job já na fila (INPUT); os passos rodam em segundo plano.</summary>
    public Job Submeter(string jcl, string owner)
    {
        var linhas = jcl.Replace("\r", "").Split('\n').Where(l => l.StartsWith("//", StringComparison.Ordinal) && !l.StartsWith("//*", StringComparison.Ordinal)).ToList();
        var job = linhas.Count > 0 ? CartaoJob.Match(linhas[0]) : Match.Empty;
        string nome;
        Job novo;
        lock (_jobs)
        {
            var id = $"JOB{_proximo++:00000}";
            if (!job.Success)
            {
                novo = new Job { Nome = "????????", Id = id, Owner = owner, Jcl = jcl, Passos = [], Status = "OUTPUT", Retcode = "JCL ERROR" };
                _jobs.Add(novo);
                return novo;
            }
            nome = job.Groups[1].Value;
            var restart = Regex.Match(job.Groups[2].Value, @"RESTART=([A-Z0-9#@$]+)");
            var passos = new List<Passo>();
            foreach (var l in linhas.Skip(1))
            {
                if (CartaoExec.Match(l) is { Success: true } e)
                {
                    var parm = Regex.Match(e.Groups[3].Value, @"PARM='([^']*)'");
                    passos.Add(new Passo
                    {
                        Nome = e.Groups[1].Value, Programa = e.Groups[2].Value, Parm = parm.Success ? parm.Groups[1].Value : "",
                        CondRcMaiorQue4 = e.Groups[3].Value.Contains("COND=(4,LT)", StringComparison.Ordinal),
                    });
                }
                else if (CartaoDd.Match(l) is { Success: true } d && passos.Count > 0)
                {
                    var dsn = Regex.Match(d.Groups[2].Value, @"DSN=([A-Z0-9.#@$()]+)");
                    passos[^1].Dds[d.Groups[1].Value] = dsn.Success ? dsn.Groups[1].Value : "SYSOUT";
                }
            }
            novo = new Job { Nome = nome, Id = id, Owner = owner, Jcl = jcl, Passos = passos, Restart = restart.Success ? restart.Groups[1].Value : null };
            // o relógio da madrugada: um job novo começa à 1h; o que volta depois de um abend começa 15 min depois da queda (o operador reage)
            if (Ultimo is { Retcode: { } rc } && rc.StartsWith("ABEND", StringComparison.Ordinal)) Relogio.Hora += TimeSpan.FromMinutes(15);
            else Relogio = new RelogioDoLote();
            _jobs.Add(novo);
            Ultimo = novo;
        }
        _ = Task.Run(() => Rodar(novo));
        return novo;
    }

    private async Task Rodar(Job job)
    {
        var log = Saida(job, 2, "JESMSGLG", "JES2");
        var jclOut = Saida(job, 3, "JESJCL", "JES2");
        var sysmsg = Saida(job, 4, "JESYSMSG", "JES2");
        jclOut.Registros.AddRange(job.Jcl.Replace("\r", "").Split('\n').Where(l => l.Length > 0));
        await Task.Delay(400);                              // na fila de entrada (INPUT)
        job.Status = "ACTIVE";
        log.Registros.Add($"{Relogio.Texto}  IEF403I {job.Nome} - STARTED - TIME={Hms()}");
        var maiorRc = 0;
        var iniciou = job.Restart is null;
        var id = 102;
        foreach (var p in job.Passos)
        {
            if (!iniciou && p.Nome == job.Restart) iniciou = true;
            if (!iniciou)
            {
                sysmsg.Registros.Add($"IEF272I {job.Nome} {p.Nome} - STEP WAS NOT EXECUTED.");
                continue;
            }
            if (p.CondRcMaiorQue4 && maiorRc > 4)
            {
                sysmsg.Registros.Add($"IEF202I {job.Nome} {p.Nome} - STEP WAS NOT RUN BECAUSE OF CONDITION CODES");
                continue;
            }
            job.PassoAtual = p.Nome;
            var sysprint = Saida(job, id++, "SYSPRINT", p.Nome);
            var r = await programas.RodarAsync(p, this, job, sysprint.Registros);
            if (r.Abend is { } abend)
            {
                log.Registros.Add($"{Relogio.Texto}  IEF450I {job.Nome} {p.Nome} - ABEND={abend} U0000 REASON=00000000  TIME={Hms()}");
                sysmsg.Registros.Add($"IEF450I {job.Nome} {p.Nome} - ABEND={abend} U0000 REASON=00000000");
                job.Retcode = $"ABEND {abend}";
                break;
            }
            sysmsg.Registros.Add($"IEF142I {job.Nome} {p.Nome} - STEP WAS EXECUTED - COND CODE {r.Rc:0000}");
            maiorRc = Math.Max(maiorRc, r.Rc);
        }
        job.Retcode ??= $"CC {maiorRc:0000}";
        job.PassoAtual = null;
        log.Registros.Add($"{Relogio.Texto}  IEF404I {job.Nome} - ENDED - TIME={Hms()}");
        job.Status = "OUTPUT";
    }

    private string Hms() => $"{(int)Relogio.Hora.TotalHours:00}.{Relogio.Hora.Minutes:00}.{Relogio.Hora.Seconds:00}";

    private static SaidaDoSpool Saida(Job job, int id, string dd, string passo)
    {
        var s = new SaidaDoSpool { Id = id, DdName = dd, StepName = passo };
        lock (job.Spool) job.Spool.Add(s);
        return s;
    }
}

/// <summary>O resultado de um passo: o código de retorno, ou o abend.</summary>
public sealed record ResultadoDoPasso(int Rc, string? Abend = null);

/// <summary>O estado do lote para o painel (fora do z/OSMF: o progresso, o checkpoint e as linhas presas).</summary>
public sealed class EstadoDoLote
{
    public int Total { get; set; }
    public int Processados { get; set; }
    public int UltimoCommit { get; set; }
    public int Commits { get; set; }
    public int LinhasPresas { get; set; }
    public int? RecomecouDepoisDe { get; set; }
    public string? Modo { get; set; }
    public bool Rodando { get; set; }
    public Stopwatch Cronometro { get; } = new();
}
