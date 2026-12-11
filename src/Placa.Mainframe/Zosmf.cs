using System.Text.Json;
using System.Text.Json.Nodes;
using Placa.Plataforma;

namespace Placa.Mainframe;

/// <summary>
/// O z/OSMF simulado: a operação do mainframe por REST, com os caminhos, os cabeçalhos e os campos da documentação da IBM
/// (z/OS 3.1, "z/OS jobs REST interface" e "z/OS data set and file REST interface"). Só o que a aula usa:
/// jobs: submeter o JCL, o status, a lista do spool e o conteúdo de cada saída; data sets: listar, criar, gravar, ler e apagar.
/// Como no z/OSMF, toda chamada precisa do cabeçalho X-CSRF-ZOSMF-HEADER (com qualquer valor). A autenticação não é simulada.
/// </summary>
public static class Zosmf
{
    private const string Owner = "PLACAOP";

    public static void Mapear(WebApplication app, Jes jes)
    {
        var porta = $"*:{Portas.Zosmf}";
        string Base(HttpRequest r) => $"{r.Scheme}://{r.Host}";

        JsonObject Doc(Job j, string baseUrl)
        {
            var url = $"{baseUrl}/zosmf/restjobs/jobs/{j.Nome}/{j.Id}";
            return new JsonObject
            {
                ["jobid"] = j.Id, ["jobname"] = j.Nome, ["subsystem"] = "JES2", ["owner"] = j.Owner, ["status"] = j.Status,
                ["type"] = "JOB", ["class"] = "A", ["retcode"] = j.Retcode, ["url"] = url, ["files-url"] = url + "/files",
                ["job-correlator"] = j.Correlator,
                ["phase"] = j.Status == "OUTPUT" ? 20 : null,
                ["phase-name"] = j.Status == "OUTPUT" ? "Job is on the hard copy queue" : null,
            };
        }

        // o filtro do cabeçalho: sem ele, o z/OSMF responde com o IZUG846W
        app.Use(async (ctx, proximo) =>
        {
            if (ctx.Connection.LocalPort == Portas.Zosmf && ctx.Request.Path.StartsWithSegments("/zosmf")
                && !ctx.Request.Headers.ContainsKey("X-CSRF-ZOSMF-HEADER"))
            {
                ctx.Response.StatusCode = 403;
                await ctx.Response.WriteAsJsonAsync(new JsonObject
                {
                    ["category"] = 8, ["rc"] = 8, ["reason"] = 0,
                    ["message"] = "IZUG846W: An HTTP request for a z/OSMF REST service was received from a remote site. The request was rejected (simulado: falta o cabeçalho X-CSRF-ZOSMF-HEADER).",
                });
                return;
            }
            await proximo();
        });

        // ── jobs
        app.MapPut("/zosmf/restjobs/jobs", async (HttpRequest req) =>
        {
            string jcl;
            if (req.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true)
            {
                var corpo = await JsonSerializer.DeserializeAsync<JsonObject>(req.Body);
                var arquivo = corpo?["file"]?.GetValue<string>() ?? "";
                var nome = arquivo.TrimStart('/').Trim('\'');
                if (jes.DataSetDe(nome) is not { } ds) return Erro(404, $"o data set {nome} não existe");
                jcl = string.Join('\n', ds.Registros);
            }
            else
            {
                using var r = new StreamReader(req.Body);
                jcl = await r.ReadToEndAsync();
            }
            var job = jes.Submeter(jcl, Owner);
            return Results.Json(Doc(job, Base(req)), statusCode: 201);
        }).RequireHost(porta);

        app.MapGet("/zosmf/restjobs/jobs", (HttpRequest req, string? prefix, string? owner) =>
            Results.Json(new JsonArray(jes.Jobs(prefix).Select(j => (JsonNode)Doc(j, Base(req))).ToArray()))).RequireHost(porta);

        app.MapGet("/zosmf/restjobs/jobs/{nome}/{id}", (HttpRequest req, string nome, string id) =>
            jes.JobDe(nome, id) is { } j ? Results.Json(Doc(j, Base(req))) : Erro(404, $"o job {nome}({id}) não existe")).RequireHost(porta);

        app.MapGet("/zosmf/restjobs/jobs/{nome}/{id}/files", (HttpRequest req, string nome, string id) =>
        {
            if (jes.JobDe(nome, id) is not { } j) return Erro(404, $"o job {nome}({id}) não existe");
            List<SaidaDoSpool> saidas;
            lock (j.Spool) saidas = j.Spool.OrderBy(s => s.Id).ToList();
            var url = $"{Base(req)}/zosmf/restjobs/jobs/{j.Nome}/{j.Id}/files";
            return Results.Json(new JsonArray(saidas.Select(s => (JsonNode)new JsonObject
            {
                ["jobid"] = j.Id, ["jobname"] = j.Nome, ["subsystem"] = "JES2", ["id"] = s.Id, ["stepname"] = s.StepName,
                ["procstep"] = s.ProcStep, ["class"] = "X", ["ddname"] = s.DdName, ["record-count"] = s.Registros.Count,
                ["byte-count"] = s.Registros.Sum(x => x.Length + 1), ["records-url"] = $"{url}/{s.Id}/records",
                ["recfm"] = "FB", ["lrecl"] = 133, ["job-correlator"] = j.Correlator,
            }).ToArray()));
        }).RequireHost(porta);

        app.MapGet("/zosmf/restjobs/jobs/{nome}/{id}/files/{arquivo:int}/records", (string nome, string id, int arquivo) =>
        {
            if (jes.JobDe(nome, id) is not { } j) return Erro(404, $"o job {nome}({id}) não existe");
            SaidaDoSpool? s;
            lock (j.Spool) s = j.Spool.FirstOrDefault(x => x.Id == arquivo);
            return s is null ? Erro(404, $"a saída {arquivo} não existe") : Results.Text(string.Join('\n', s.Registros) + "\n", "text/plain; charset=utf-8");
        }).RequireHost(porta);

        // ── data sets
        app.MapGet("/zosmf/restfiles/ds", (string? dslevel) =>
        {
            var itens = jes.DataSets(dslevel);
            return Results.Json(new JsonObject
            {
                ["items"] = new JsonArray(itens.Select(d => (JsonNode)new JsonObject { ["dsname"] = d.Nome }).ToArray()),
                ["returnedRows"] = itens.Count, ["JSONversion"] = 1,
            });
        }).RequireHost(porta);

        app.MapPost("/zosmf/restfiles/ds/{nome}", async (string nome, HttpRequest req) =>
        {
            var a = await JsonSerializer.DeserializeAsync<JsonObject>(req.Body) ?? [];
            var ds = new DataSet
            {
                Nome = nome.ToUpperInvariant(), Dsorg = a["dsorg"]?.GetValue<string>() ?? "PS", Recfm = a["recfm"]?.GetValue<string>() ?? "FB",
                Lrecl = a["lrecl"]?.GetValue<int>() ?? 80, Blksize = a["blksize"]?.GetValue<int>() ?? 27920, Volser = a["volser"]?.GetValue<string>() ?? "PLC001",
            };
            return jes.Criar(ds) ? Results.StatusCode(201) : Erro(500, $"o data set {ds.Nome} já existe");
        }).RequireHost(porta);

        app.MapPut("/zosmf/restfiles/ds/{nome}", async (string nome, HttpRequest req) =>
        {
            if (jes.DataSetDe(nome) is not { } ds) return Erro(404, $"o data set {nome.ToUpperInvariant()} não existe: crie com POST antes");
            using var r = new StreamReader(req.Body);
            var texto = await r.ReadToEndAsync();
            ds.Registros = texto.Replace("\r", "").Split('\n').Where(l => l.Length > 0).Select(l => l.PadRight(ds.Lrecl)[..ds.Lrecl]).ToList();
            return Results.NoContent();
        }).RequireHost(porta);

        app.MapGet("/zosmf/restfiles/ds/{nome}", (string nome) =>
            jes.DataSetDe(nome) is { } ds
                ? Results.Text(string.Join('\n', ds.Registros.Select(x => x.TrimEnd())) + "\n", "text/plain; charset=utf-8")
                : Erro(404, $"o data set {nome.ToUpperInvariant()} não existe")).RequireHost(porta);

        app.MapDelete("/zosmf/restfiles/ds/{nome}", (string nome) =>
            jes.Apagar(nome) ? Results.NoContent() : Erro(404, $"o data set {nome.ToUpperInvariant()} não existe")).RequireHost(porta);
    }

    private static IResult Erro(int status, string mensagem) => Results.Json(new JsonObject
    {
        ["category"] = 6, ["rc"] = 4, ["reason"] = 0, ["message"] = mensagem,
    }, statusCode: status);
}
