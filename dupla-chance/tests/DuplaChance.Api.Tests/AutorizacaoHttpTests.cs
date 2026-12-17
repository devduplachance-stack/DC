using DuplaChance.Shared.Domain;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DuplaChance.Api.Tests;

// Matriz de autorizacao por HTTP real (a que era conferida por curl), agora automatica: quem pode
// chamar o que, e que o clientId das acoes do cliente vem sempre do token.
[Collection(ColecaoApi.Nome)]
public sealed class AutorizacaoHttpTests
{
    private static readonly Guid Qualquer = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private readonly ApiFixture _api;

    public AutorizacaoHttpTests(ApiFixture api) => _api = api;

    private static Task<HttpResponseMessage> Chamar(HttpClient http, string metodo, string rota)
        => metodo == "GET" ? http.GetAsync(rota) : http.PostAsJsonAsync(rota, new { });

    // --- sem token ---

    public static TheoryData<string, string> Protegidos => new()
    {
        { "POST", "/api/ingestao/atualizar" },
        { "GET", "/api/risco/parametros" },
        { "POST", "/api/apostas" },
        { "GET", "/api/bilhetes" },
        { "POST", $"/api/bilhetes/{Qualquer}/liquidar" },
        { "POST", "/api/carteira/creditos" },
        { "GET", $"/api/carteira/{Qualquer}/saldo" },
        { "GET", $"/api/carteira/{Qualquer}/conta" },
        { "POST", $"/api/carteira/{Qualquer}/bloquear" },
        { "POST", $"/api/carteira/{Qualquer}/desbloquear" },
        { "POST", $"/api/carteira/{Qualquer}/quitar-pendencia" },
        { "POST", "/api/fechamento" },
        { "POST", "/api/fechamento/vencer-pendencias" },
        { "GET", "/api/identidade/clientes" },
        { "GET", "/api/identidade/eu" },
        { "GET", "/api/identidade/2fa/status" },
        { "POST", "/api/identidade/2fa/iniciar" },
        { "POST", "/api/identidade/2fa/confirmar" },
        { "POST", "/api/identidade/2fa/codigos-recuperacao" },
        { "POST", "/api/identidade/2fa/desativar" },
        { "POST", $"/api/identidade/usuarios/{Qualquer}/resetar-2fa" },
        { "POST", $"/api/identidade/usuarios/{Qualquer}/destravar-2fa" },
        { "GET", "/api/auditoria" },
    };

    [Theory]
    [MemberData(nameof(Protegidos))]
    public async Task Sem_token_da_401(string metodo, string rota)
    {
        var r = await Chamar(_api.Http(), metodo, rota);

        r.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{metodo} {rota}");
    }

    [Fact]
    public async Task Token_invalido_da_401()
    {
        var r = await _api.Http("nao.e.um.jwt").GetAsync("/api/bilhetes");

        r.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // --- abertos ---

    [Fact]
    public async Task Login_cadastro_e_health_sao_abertos_sem_token()
    {
        var http = _api.Http();

        (await http.GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK);
        // Senha errada: 401 da regra de login (chegou ao endpoint), nao do JwtBearer.
        var login = await http.PostAsJsonAsync("/api/identidade/login", new { login = "ninguem@teste.dev", senha = "errada123" });
        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _api.EntrarAsync("gerente@duplachance.dev", "Gerente@dev123")).Should().NotBeNullOrEmpty();
        // CPF invalido: 400 da validacao do cadastro (chegou ao endpoint).
        var cadastro = await http.PostAsJsonAsync("/api/identidade/cadastro", new
        {
            login = "x@teste.dev", senha = "senha-forte-123", nome = "X", cpf = "123",
            dataNascimento = "1990-01-01", chavePix = "x", aceiteRegulamento = true,
        });
        cadastro.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Precos_sao_publicos_sem_token()
    {
        // Vitrine publica: o visitante ve jogos e odds; apostar continua exigindo token (Protegidos).
        var r = await _api.Http().GetAsync("/api/ingestao/precos");

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApiFixture.LerAsync(r)).GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Limites_da_casa_sao_publicos_e_vem_da_config_de_risco()
    {
        // A vitrine usa a odd maxima por selecao para desabilitar a celula do placar exato que o aceite recusaria.
        var r = await _api.Http().GetAsync("/api/risco/limites");

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        var corpo = await ApiFixture.LerAsync(r);
        corpo.GetProperty("oddMaximaPorSelecao").GetDecimal().Should().Be(500m);
        corpo.GetProperty("tetoOddCombinada").GetDecimal().Should().Be(1000m);
        corpo.GetProperty("tetoRetornoPorBilhete").GetDecimal().Should().Be(50000m);
    }

    [Fact]
    public async Task Vitrine_e_publica_com_whitelist_ordenada_e_turbinadas()
    {
        var r = await _api.Http().GetAsync("/api/vitrine");

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        var corpo = await ApiFixture.LerAsync(r);
        var ligas = corpo.GetProperty("ligasPrincipais").EnumerateArray().Select(l => l.GetString()).ToList();
        ligas.Should().StartWith("soccer_epl", "a whitelist padrao comeca pela Premier League");
        foreach (var t in corpo.GetProperty("turbinadas").EnumerateArray())
            t.GetProperty("oddTurbinada").GetDecimal().Should().BeGreaterThan(t.GetProperty("oddOriginal").GetDecimal());
    }

    [Fact]
    public async Task Aposta_sugerida_do_jogo_e_publica_e_so_do_proprio_jogo()
    {
        var jogos = (await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/ingestao/precos"))).EnumerateArray()
            .Select(j => j.GetProperty("jogo").GetString()!).ToList();
        var comSugestao = 0;
        foreach (var jogo in jogos)
        {
            var r = await _api.Http().GetAsync($"/api/vitrine/jogos/{Uri.EscapeDataString(jogo)}/sugerida");
            r.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NoContent);
            if (r.StatusCode != HttpStatusCode.OK) continue;
            comSugestao++;
            var o = await ApiFixture.LerAsync(r);
            o.GetProperty("jogo").GetString().Should().Be(jogo);
            o.GetProperty("pernas").EnumerateArray().Should().OnlyContain(p => p.GetProperty("jogo").GetString() == jogo);
            o.GetProperty("fator").GetDecimal().Should().Be(1m);
        }
        comSugestao.Should().BeGreaterThan(0, "o feed simulado tem 1x2 + totais: o modelo monta o combo");
    }

    [Fact]
    public async Task As_rotas_da_vitrine_servem_do_cache_sem_rodar_o_modelo_por_request()
    {
        var montador = (DuplaChance.Ingestao.Vitrine.MontadorTurbinadas)_api.Servicos.GetService(typeof(DuplaChance.Ingestao.Vitrine.MontadorTurbinadas))!;
        var book = (DuplaChance.Ingestao.PriceBook)_api.Servicos.GetService(typeof(DuplaChance.Ingestao.PriceBook))!;
        var jogos = (await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/ingestao/precos"))).EnumerateArray()
            .Select(j => j.GetProperty("jogo").GetString()!).ToList();
        (await _api.Http().GetAsync("/api/vitrine")).StatusCode.Should().Be(HttpStatusCode.OK);

        var (ciclo, recalculos) = (book.Ciclo, montador.Recalculos);
        for (var i = 0; i < 10; i++)
        {
            (await _api.Http().GetAsync("/api/vitrine")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await _api.Http().GetAsync("/api/vitrine/esporte/futebol")).StatusCode.Should().Be(HttpStatusCode.OK);
            foreach (var jogo in jogos)
                (await _api.Http().GetAsync($"/api/vitrine/jogos/{Uri.EscapeDataString(jogo)}/sugerida")).StatusCode
                    .Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NoContent);
        }

        // Um recalculo por ciclo do feed (+1 de um pre-calculo que ja estivesse agendado), nunca um por request.
        (montador.Recalculos - recalculos).Should().BeLessThanOrEqualTo(book.Ciclo - ciclo + 1);
    }

    [Fact]
    public async Task Apos_o_seed_os_caches_da_vitrine_ja_estao_prontos_e_nenhuma_request_os_constroi()
    {
        using var fabrica = ApiFixture.CriarFabrica(limiteLoginPorIp: 100_000);
        var sp = fabrica.Services; // sobe o host: seed + pre-aquecimento, sem nenhuma request ainda
        var montador = sp.GetRequiredService<DuplaChance.Ingestao.Vitrine.MontadorTurbinadas>();
        var catalogo = sp.GetRequiredService<DuplaChance.Ingestao.Vitrine.CatalogoVitrine>();
        var precos = sp.GetRequiredService<DuplaChance.Ingestao.PrecosPublicados>();

        montador.Recalculos.Should().BeGreaterThan(0, "turbinadas/sugeridas montadas no startup");
        catalogo.Montagens.Should().BeGreaterThan(0, "catalogo montado no startup");
        precos.Montagens.Should().BeGreaterThan(0, "/precos montado no startup");

        var http = fabrica.CreateClient();
        foreach (var rota in new[] { "/api/vitrine/esportes", "/api/vitrine/ligas?esporte=futebol", "/api/vitrine/esporte/futebol", "/api/vitrine",
                     "/api/ingestao/precos?esporte=futebol&destaque=true&limite=6", "/api/vitrine/jogos/fla-cor/sugerida", "/api/vitrine/busca?q=fla" })
            (await http.GetAsync(rota)).StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NoContent);

        montador.RecalculosSobDemanda.Should().Be(0, "nenhuma request roda o modelo");
        catalogo.MontagensAFrio.Should().Be(0);
        precos.MontagensAFrio.Should().Be(0);
    }

    [Fact]
    public async Task Precos_sao_montados_uma_vez_por_ciclo_do_book()
    {
        var publicados = (DuplaChance.Ingestao.PrecosPublicados)_api.Servicos.GetService(typeof(DuplaChance.Ingestao.PrecosPublicados))!;
        var book = (DuplaChance.Ingestao.PriceBook)_api.Servicos.GetService(typeof(DuplaChance.Ingestao.PriceBook))!;
        (await _api.Http().GetAsync("/api/ingestao/precos")).StatusCode.Should().Be(HttpStatusCode.OK);

        var (ciclo, montagens) = (book.Ciclo, publicados.Montagens);
        foreach (var q in new[] { "", "?esporte=futebol&destaque=true&limite=6", "?liga=soccer_epl", "?jogo=fla-cor", "?limite=2&offset=2" })
            for (var i = 0; i < 5; i++)
                (await _api.Http().GetAsync("/api/ingestao/precos" + q)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Uma montagem por ciclo (ou escudo novo), nunca uma copia do book por request.
        (publicados.Montagens - montagens).Should().BeLessThanOrEqualTo(book.Ciclo - ciclo + 1);
    }

    [Fact]
    public async Task Catalogo_da_vitrine_e_publico_menu_landing_ligas_e_busca()
    {
        var esportes = (await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/vitrine/esportes"))).EnumerateArray()
            .ToDictionary(e => e.GetProperty("esporte").GetString()!, e => e.GetProperty("quantidade").GetInt32());
        esportes.Keys.Should().Contain(["futebol", "basquete", "futebol-americano", "tenis"]);
        esportes["futebol"].Should().BeGreaterThan(0);
        esportes["tenis"].Should().Be(0, "o feed simulado so tem futebol: os outros ficam \"em breve\"");

        var landing = await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/vitrine/esporte/futebol"));
        landing.GetProperty("ligasPopulares").EnumerateArray().Select(l => l.GetProperty("id").GetString())
            .Should().Equal("soccer_epl", "soccer_brazil_campeonato");
        landing.GetProperty("destaque").GetArrayLength().Should().BeInRange(1, 6);
        landing.TryGetProperty("turbinadas", out _).Should().BeTrue();
        (await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/vitrine/esporte/basquete"))).GetProperty("turbinadas").GetArrayLength().Should().Be(0);
        (await _api.Http().GetAsync("/api/vitrine/esporte/curling")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var ligas = (await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/vitrine/ligas?esporte=futebol"))).EnumerateArray().ToList();
        ligas.Select(l => l.GetProperty("nome").GetString()).Should().Contain("Brasileirão Série A");

        var busca = (await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/vitrine/busca?q=flamengo"))).EnumerateArray().ToList();
        busca.Should().Contain(r => r.GetProperty("tipo").GetString() == "jogo" && r.GetProperty("id").GetString() == "fla-cor");
        var buscaLiga = (await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/vitrine/busca?q=brasileirao"))).EnumerateArray().First();
        buscaLiga.GetProperty("tipo").GetString().Should().Be("liga");
        buscaLiga.GetProperty("id").GetString().Should().Be("soccer_brazil_campeonato");
    }

    [Fact]
    public async Task Precos_ao_vivo_filtram_so_os_jogos_em_andamento_e_o_menu_conta_os_ao_vivo()
    {
        var book = (DuplaChance.Ingestao.PriceBook)_api.Servicos.GetService(typeof(DuplaChance.Ingestao.PriceBook))!;
        var id = new FixtureId("teste-ao-vivo-http");
        book.Atualizar(new DuplaChance.Ingestao.LoteOdds([new Fixture(id, "soccer_epl", "Casa AV", "Fora AV", DateTimeOffset.UtcNow.AddMinutes(-30), FixtureStatus.Live,
            Liga: "Premier League")],
            [
                new Market(new MarketId("teste-ao-vivo-http:1x2"), id, "1x2", "Resultado final", PriceState.Open, AoVivo: true),
                new Market(new MarketId("teste-ao-vivo-http:escanteios"), id, "total_escanteios_9.5", "Total de escanteios", PriceState.Open),
            ], [], []), DateTimeOffset.UtcNow);
        try
        {
            var aoVivo = (await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/ingestao/precos?aoVivo=true"))).EnumerateArray()
                .Select(j => (Id: j.GetProperty("jogo").GetString(), Status: j.GetProperty("status").GetString())).ToList();
            aoVivo.Should().Contain(j => j.Id == id.Value);
            aoVivo.Should().OnlyContain(j => j.Status == "Live" || j.Status == "Suspended");

            // Cada mercado diz se e ao vivo: o pre-jogo de um jogo ao vivo fica fechado para sempre (o front o esconde).
            var mercados = (await ApiFixture.LerAsync(await _api.Http().GetAsync($"/api/ingestao/precos?jogo={id.Value}"))).EnumerateArray().Single()
                .GetProperty("mercados").EnumerateArray()
                .ToDictionary(m => m.GetProperty("mercado").GetString()!, m => (AoVivo: m.GetProperty("aoVivo").GetBoolean(), Aberto: m.GetProperty("aberto").GetBoolean()));
            mercados["teste-ao-vivo-http:1x2"].Should().Be((true, true));
            mercados["teste-ao-vivo-http:escanteios"].Should().Be((false, false));

            var futebol = (await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/vitrine/esportes"))).EnumerateArray()
                .Single(e => e.GetProperty("esporte").GetString() == "futebol");
            futebol.GetProperty("aoVivo").GetInt32().Should().BeGreaterThanOrEqualTo(1);
        }
        finally
        {
            book.RemoverJogo(id);
        }
    }

    [Fact]
    public async Task Precos_filtram_por_liga_jogo_destaque_e_paginam()
    {
        async Task<List<string>> Ids(string q) => (await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/ingestao/precos" + q)))
            .EnumerateArray().Select(j => j.GetProperty("jogo").GetString()!).ToList();

        var todos = await Ids("");
        var brasil = await Ids("?liga=soccer_brazil_campeonato");
        brasil.Should().Contain("fla-cor").And.NotBeEmpty();
        brasil.Should().BeSubsetOf(todos);
        (await Ids("?liga=soccer_epl")).Should().NotIntersectWith(brasil);
        (await Ids("?jogo=fla-cor")).Should().Equal("fla-cor");
        (await Ids("?esporte=tenis")).Should().BeEmpty();
        (await Ids("?limite=2")).Should().Equal(todos.Take(2));
        (await Ids("?limite=2&offset=2")).Should().Equal(todos.Skip(2).Take(2));
        var destaque = await Ids("?esporte=futebol&destaque=true&limite=3");
        destaque.Should().HaveCountLessThanOrEqualTo(3).And.NotBeEmpty().And.BeSubsetOf(todos);
    }

    [Fact]
    public async Task Precos_trazem_os_metadados_do_jogo_para_agrupar_por_liga()
    {
        var jogos = (await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/ingestao/precos"))).EnumerateArray().ToList();

        var fla = jogos.Single(j => j.GetProperty("jogo").GetString() == "fla-cor");
        fla.GetProperty("liga").GetString().Should().Be("Brasileirão Série A");
        fla.GetProperty("pais").GetString().Should().Be("Brasil");
        fla.GetProperty("rodada").GetString().Should().NotBeNullOrWhiteSpace();
        fla.GetProperty("estadio").GetString().Should().Be("Maracanã");
        fla.GetProperty("cidade").GetString().Should().Be("Rio de Janeiro");
        fla.GetProperty("arbitro").GetString().Should().NotBeNullOrWhiteSpace();
        fla.GetProperty("arbitroPais").GetString().Should().Be("BRA");
        // Escudo so sai quando CONHECIDO (aqui nenhum foi resolvido): null, o front desenha o brasao sem pedir imagem.
        // A publicacao do escudo conhecido e testada em EscudosHttpTests.
        fla.GetProperty("ligaLogoUrl").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        fla.GetProperty("mandanteLogoUrl").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        fla.GetProperty("visitanteLogoUrl").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);

        jogos.Select(j => j.GetProperty("liga").GetString()).Distinct().Should().Contain(["Brasileirão Série A", "Premier League"]);
    }

    [Fact]
    public async Task OpenAPI_descreve_os_metadados_do_jogo_como_opcionais()
    {
        var doc = await ApiFixture.LerAsync(await _api.Http().GetAsync("/swagger/v1/swagger.json"));
        var schema = doc.GetProperty("components").GetProperty("schemas").GetProperty("PrecosJogoResposta");
        var props = schema.GetProperty("properties");
        var obrigatorios = schema.TryGetProperty("required", out var req)
            ? req.EnumerateArray().Select(x => x.GetString()).ToList()
            : [];

        foreach (var campo in new[] { "liga", "pais", "rodada", "ligaLogoUrl", "mandanteLogoUrl", "visitanteLogoUrl",
                     "estadio", "cidade", "arbitro", "arbitroPais" })
        {
            props.GetProperty(campo).GetProperty("nullable").GetBoolean().Should().BeTrue(campo);
            obrigatorios.Should().NotContain(campo);
        }
        // O contrato antigo continua obrigatorio.
        obrigatorios.Should().Contain(["jogo", "mandante", "visitante", "inicio", "status", "mercados"]);
    }

    // --- cliente nas rotas de gestao ---

    public static TheoryData<string, string> Gestao => new()
    {
        { "POST", "/api/carteira/creditos" },
        { "POST", $"/api/bilhetes/{Qualquer}/liquidar" },
        { "POST", "/api/fechamento" },
        { "POST", "/api/fechamento/vencer-pendencias" },
        { "GET", "/api/identidade/clientes" },
        { "GET", "/api/auditoria" },
        { "POST", $"/api/carteira/{Qualquer}/bloquear" },
        { "POST", $"/api/carteira/{Qualquer}/desbloquear" },
        { "POST", $"/api/carteira/{Qualquer}/quitar-pendencia" },
        { "POST", "/api/ingestao/atualizar" },
        { "GET", "/api/risco/parametros" },
    };

    [Theory]
    [MemberData(nameof(Gestao))]
    public async Task Cliente_nas_rotas_de_gestao_da_403(string metodo, string rota)
    {
        var cliente = await _api.NovoClienteAsync();

        var r = await Chamar(_api.Http(cliente.Token), metodo, rota);

        r.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{metodo} {rota}");
    }

    [Theory]
    [InlineData("GET", "/api/identidade/clientes")]
    [InlineData("GET", "/api/auditoria")]
    [InlineData("GET", "/api/risco/parametros")]
    public async Task Gerente_e_admin_acessam_as_rotas_de_gestao(string metodo, string rota)
    {
        (await Chamar(_api.Http(_api.TokenGerente), metodo, rota)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Chamar(_api.Http(_api.TokenAdmin), metodo, rota)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // --- aposta ---

    [Fact]
    public async Task Gerente_tentando_apostar_da_403()
    {
        var corpo = await _api.CorpoApostaAsync(Guid.NewGuid(), 10m);

        var r = await _api.Http(_api.TokenGerente).PostAsJsonAsync("/api/apostas", corpo);

        r.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Cliente_aposta_com_o_clienteId_de_outro_no_corpo_e_debita_o_proprio()
    {
        var ana = await _api.NovoClienteAsync();
        var bruno = await _api.NovoClienteAsync();
        await _api.CreditarAsync(ana.ClienteId, 100m);
        await _api.CreditarAsync(bruno.ClienteId, 100m);

        var corpo = await _api.CorpoApostaAsync(clienteIdNoCorpo: bruno.ClienteId, valor: 25m);
        var r = await _api.Http(ana.Token).PostAsJsonAsync("/api/apostas", corpo);

        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        (await _api.SaldoAsync(ana.ClienteId)).Should().Be(75m);   // o token manda
        (await _api.SaldoAsync(bruno.ClienteId)).Should().Be(100m); // o corpo e ignorado
    }

    // --- dono OU gestao ---

    [Theory]
    [InlineData("saldo")]
    [InlineData("conta")]
    public async Task Cliente_ve_o_proprio_saldo_e_conta_mas_nao_os_de_outro(string recurso)
    {
        var ana = await _api.NovoClienteAsync();
        var bruno = await _api.NovoClienteAsync();
        var http = _api.Http(ana.Token);

        (await http.GetAsync($"/api/carteira/{ana.ClienteId}/{recurso}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await http.GetAsync($"/api/carteira/{bruno.ClienteId}/{recurso}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _api.Http(_api.TokenGerente).GetAsync($"/api/carteira/{bruno.ClienteId}/{recurso}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Cliente_pedindo_bilhetes_de_outro_recebe_so_os_proprios()
    {
        var ana = await _api.NovoClienteAsync();
        var bruno = await _api.NovoClienteAsync();
        await _api.CreditarAsync(ana.ClienteId, 100m);
        await _api.CreditarAsync(bruno.ClienteId, 100m);
        var (bilheteAna, _) = await _api.ApostarAsync(ana, 10m);
        var (bilheteBruno, _) = await _api.ApostarAsync(bruno, 10m);

        var r = await _api.Http(ana.Token).GetAsync($"/api/bilhetes?clienteId={bruno.ClienteId}");

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        var bilhetes = (await ApiFixture.LerAsync(r)).EnumerateArray().ToList();
        bilhetes.Should().NotBeEmpty();
        bilhetes.Should().OnlyContain(b => b.GetProperty("clienteId").GetGuid() == ana.ClienteId);
        bilhetes.Select(b => b.GetProperty("id").GetGuid()).Should().Contain(bilheteAna).And.NotContain(bilheteBruno);

        // O gerente filtra pelo cliente pedido.
        var doGerente = await _api.Http(_api.TokenGerente).GetAsync($"/api/bilhetes?clienteId={bruno.ClienteId}");
        (await ApiFixture.LerAsync(doGerente)).EnumerateArray()
            .Should().OnlyContain(b => b.GetProperty("clienteId").GetGuid() == bruno.ClienteId);
    }

    // --- acoes do gerente ---

    [Fact]
    public async Task Gerente_credita_liquida_bloqueia_desbloqueia_e_quita_pendencia()
    {
        var cliente = await _api.NovoClienteAsync();
        var gerente = _api.Http(_api.TokenGerente);

        // Credita.
        await _api.CreditarAsync(cliente.ClienteId, 100m);
        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(100m);

        // Liquida (perdeu) a aposta do cliente.
        var (bilhete, selecao) = await _api.ApostarAsync(cliente, 30m);
        var liquidar = await gerente.PostAsJsonAsync($"/api/bilhetes/{bilhete}/liquidar",
            new { resultados = new Dictionary<string, string> { [selecao] = "Lost" } });
        liquidar.StatusCode.Should().Be(HttpStatusCode.OK, await liquidar.Content.ReadAsStringAsync());
        (await ApiFixture.LerAsync(liquidar)).GetProperty("status").GetString().Should().Be("Perdido");

        // Fechamento: perdeu 30 -> pendencia, conta Pendente. Gerente quita -> Ativa.
        var fechamento = await gerente.PostAsJsonAsync("/api/fechamento", new { clienteId = cliente.ClienteId });
        fechamento.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApiFixture.LerAsync(fechamento)).GetProperty("novoEstado").GetString().Should().Be("Pendente");

        var quitar = await gerente.PostAsJsonAsync($"/api/carteira/{cliente.ClienteId}/quitar-pendencia", new { });
        quitar.StatusCode.Should().Be(HttpStatusCode.OK, await quitar.Content.ReadAsStringAsync());
        (await ApiFixture.LerAsync(quitar)).GetProperty("estado").GetString().Should().Be("Ativa");

        // Bloqueia e desbloqueia.
        var bloquear = await gerente.PostAsJsonAsync($"/api/carteira/{cliente.ClienteId}/bloquear", new { motivo = "teste de integracao" });
        bloquear.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApiFixture.LerAsync(bloquear)).GetProperty("estado").GetString().Should().Be("Bloqueada");

        var desbloquear = await gerente.PostAsJsonAsync($"/api/carteira/{cliente.ClienteId}/desbloquear", new { });
        desbloquear.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApiFixture.LerAsync(desbloquear)).GetProperty("estado").GetString().Should().Be("Ativa");
    }

    [Fact]
    public async Task Cliente_bloqueado_tem_a_aposta_recusada()
    {
        var cliente = await _api.NovoClienteAsync();
        await _api.CreditarAsync(cliente.ClienteId, 100m);
        (await _api.Http(_api.TokenGerente).PostAsJsonAsync($"/api/carteira/{cliente.ClienteId}/bloquear", new { motivo = "teste" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var r = await _api.Http(cliente.Token).PostAsJsonAsync("/api/apostas", await _api.CorpoApostaAsync(cliente.ClienteId, 10m));

        r.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ApiFixture.LerAsync(r)).GetProperty("motivo").GetString().Should().Be("conta bloqueada");
        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(100m);
    }

    [Fact]
    public async Task Precos_vem_na_ordem_do_feed_e_nao_na_alfabetica()
    {
        var r = await _api.Http(_api.TokenGerente).GetAsync("/api/ingestao/precos");

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        var flaCor = (await ApiFixture.LerAsync(r)).EnumerateArray().Single(j => j.GetProperty("jogo").GetString() == "fla-cor");
        var mercados = flaCor.GetProperty("mercados").EnumerateArray().ToList();
        mercados.Select(m => m.GetProperty("mercado").GetString()).Should().Equal(
            "fla-cor:1x2", "fla-cor:dupla_chance", "fla-cor:ambas_marcam",
            "fla-cor:total_gols_1.5", "fla-cor:total_gols_2.5", "fla-cor:total_gols_3.5", "fla-cor:faixa_gols");

        IEnumerable<string?> Selecoes(string mercado) => mercados
            .Single(m => m.GetProperty("mercado").GetString() == mercado)
            .GetProperty("selecoes").EnumerateArray().Select(s => s.GetProperty("selecao").GetString());

        Selecoes("fla-cor:1x2").Should().Equal("fla-cor:1x2:casa", "fla-cor:1x2:empate", "fla-cor:1x2:fora");
        Selecoes("fla-cor:ambas_marcam").Should().Equal("fla-cor:ambas_marcam:sim", "fla-cor:ambas_marcam:nao");
        Selecoes("fla-cor:dupla_chance").Should().Equal("fla-cor:dupla_chance:1x", "fla-cor:dupla_chance:12", "fla-cor:dupla_chance:x2");
    }
}
