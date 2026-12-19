using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ConversorServidor.Testes;

public class AutorizacaoTestes
{
    private sealed class ApiFalsa(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler, IHttpClientFactory
    {
        public List<HttpRequestMessage> Pedidos { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Pedidos.Add(request);
            return Task.FromResult(responder(request));
        }
    }

    private static Configuracao Config() => new() { ApiCentralUrl = "https://api.teste" };

    private static HttpRequest Pedido(string? autorizacao, string? empresa)
    {
        var ctx = new DefaultHttpContext();
        if (autorizacao is not null)
            ctx.Request.Headers.Authorization = autorizacao;
        if (empresa is not null)
            ctx.Request.Headers[Autorizacao.CabecalhoEmpresa] = empresa;
        return ctx.Request;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string corpo) =>
        new(status) { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };

    private static (Autorizacao, ApiFalsa) Montar(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var api = new ApiFalsa(responder);
        return (new Autorizacao(Config(), api, NullLogger<Autorizacao>.Instance), api);
    }

    [Fact]
    public async Task Login_liberado_passa_e_fica_em_cache()
    {
        var (aut, api) = Montar(_ => Json(HttpStatusCode.OK, """{"permitido":true,"acoes":{"usar":true,"gerir":false}}"""));
        var r = await aut.VerificarAsync(Pedido("Bearer tok123", "7"), default);
        Assert.True(r.Ok);
        Assert.Equal(7, r.Empresa);
        Assert.Equal("tok123", r.Token);
        var p = Assert.Single(api.Pedidos);
        Assert.Equal("https://api.teste/empresas/7/conversor/permissao", p.RequestUri!.ToString());
        Assert.Equal("tok123", p.Headers.Authorization!.Parameter);

        Assert.True((await aut.VerificarAsync(Pedido("Bearer tok123", "7"), default)).Ok);
        Assert.Single(api.Pedidos);   // 2ª vez veio do cache
        Assert.True((await aut.VerificarAsync(Pedido("Bearer tok123", "8"), default)).Ok);
        Assert.Equal(2, api.Pedidos.Count);   // outra empresa confere de novo
    }

    [Theory]
    [InlineData("""{"permitido":false,"acoes":{"usar":false}}""", 403)]
    [InlineData("""{"permitido":true,"acoes":{"usar":false}}""", 403)]
    [InlineData("""{"permitido":true}""", 403)]
    [InlineData("nao e json", 503)]
    public async Task Sem_permissao_de_uso_e_negado(string corpo, int status)
    {
        var (aut, _) = Montar(_ => Json(HttpStatusCode.OK, corpo));
        var r = await aut.VerificarAsync(Pedido("Bearer t", "1"), default);
        Assert.False(r.Ok);
        Assert.Equal(status, r.Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 401)]
    [InlineData(HttpStatusCode.Forbidden, 403)]
    [InlineData(HttpStatusCode.NotFound, 403)]
    [InlineData(HttpStatusCode.BadGateway, 503)]
    [InlineData(HttpStatusCode.TooManyRequests, 403)]
    public async Task Respostas_da_api_central_viram_status(HttpStatusCode daApi, int esperado)
    {
        var (aut, _) = Montar(_ => Json(daApi, "{}"));
        var r = await aut.VerificarAsync(Pedido("Bearer t", "1"), default);
        Assert.False(r.Ok);
        Assert.Equal(esperado, r.Status);
    }

    [Fact]
    public async Task Api_central_fora_do_ar_da_503()
    {
        var (aut, api) = Montar(_ => throw new HttpRequestException("recusada"));
        Assert.Equal(503, (await aut.VerificarAsync(Pedido("Bearer t", "1"), default)).Status);
        Assert.Equal(3, api.Pedidos.Count);   // tentou de novo antes de desistir
    }

    [Fact]
    public async Task Queda_passageira_da_api_central_e_repetida()
    {
        var chamadas = 0;
        var (aut, api) = Montar(_ => ++chamadas switch
        {
            1 => throw new HttpRequestException("reiniciando"),
            2 => Json(HttpStatusCode.ServiceUnavailable, "{}"),
            _ => Json(HttpStatusCode.OK, """{"permitido":true,"acoes":{"usar":true}}"""),
        });
        Assert.True((await aut.VerificarAsync(Pedido("Bearer t", "1"), default)).Ok);
        Assert.Equal(3, api.Pedidos.Count);
    }

    [Fact]
    public async Task Recusa_da_api_central_nao_e_repetida()
    {
        var (aut, api) = Montar(_ => Json(HttpStatusCode.Forbidden, "{}"));
        Assert.Equal(403, (await aut.VerificarAsync(Pedido("Bearer t", "1"), default)).Status);
        Assert.Single(api.Pedidos);
    }

    [Theory]
    [InlineData(null, "1", 401)]
    [InlineData("Basic abc", "1", 401)]
    [InlineData("Bearer gp7c_antiga", "1", 401)]
    [InlineData("Bearer t", null, 400)]
    [InlineData("Bearer t", "abc", 400)]
    [InlineData("Bearer t", "0", 400)]
    public async Task Pedido_incompleto_nem_consulta_a_api(string? autorizacao, string? empresa, int status)
    {
        var (aut, api) = Montar(_ => Json(HttpStatusCode.OK, """{"permitido":true,"acoes":{"usar":true}}"""));
        var r = await aut.VerificarAsync(Pedido(autorizacao, empresa), default);
        Assert.Equal(status, r.Status);
        Assert.Empty(api.Pedidos);
    }
}

public class RespostaErroTestes
{
    private static async Task<HttpContext> Executar(int status)
    {
        var ctx = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddLogging().BuildServiceProvider(),
        };
        ctx.Response.Body = new MemoryStream();
        await new RespostaErro(status, "API Central fora").ExecuteAsync(ctx);
        return ctx;
    }

    [Fact]
    public async Task Api_fora_do_ar_responde_503_com_retry_after()
    {
        var ctx = await Executar(503);
        Assert.Equal(503, ctx.Response.StatusCode);
        Assert.Equal(Retentativa.RetryAfterSegundos.ToString(), ctx.Response.Headers.RetryAfter.ToString());
    }

    [Fact]
    public async Task Recusa_nao_leva_retry_after()
    {
        var ctx = await Executar(422);
        Assert.Equal(422, ctx.Response.StatusCode);
        Assert.Empty(ctx.Response.Headers.RetryAfter.ToString());
    }
}
