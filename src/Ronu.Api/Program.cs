using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Ronu.Api.Data;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Ronu.Api.Middleware;
using Ronu.Api.Services;
using Ronu.Api.Services.Consentimentos;
using Ronu.Api.Services.Conta;
using Ronu.Api.Services.Email;
using Ronu.Api.Services.IA;
using Ronu.Api.Services.PlanoFamilia;
using Ronu.Api.Validacao;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

const string FrontendCorsPolicy = "FrontendLocal";

// O frontend é servido como arquivos estáticos (fora do ASP.NET), então o navegador
// trata cada porta como uma origem diferente. Liberamos só as origens usadas em
// desenvolvimento local (ex.: Live Server), nunca "*", para não abrir a API geral.
builder.Services.AddCors(options =>
{
    options.AddPolicy(FrontendCorsPolicy, policy =>
    {
        policy
            .WithOrigins("http://localhost:5500", "http://127.0.0.1:5500", "https://ronu.vercel.app", "https://ronu-frontend.vercel.app")
            .AllowAnyHeader()
            .AllowAnyMethod()
            .SetPreflightMaxAge(TimeSpan.FromMinutes(10));
    });
});

// O 400 automático do [ApiController] (DTO inválido) sai no formato dos demais
// erros da API, { mensagem }, em vez do ValidationProblemDetails padrão, que o
// frontend não lê. Ver RespostaValidacao.
// FiltroConsentimento em todos os controllers: rota autenticada sem o aceite do consentimento geral responde 403.
builder.Services.AddControllers(options => options.Filters.Add<FiltroConsentimento>())
    .ConfigureApiBehaviorOptions(options =>
    {
        options.InvalidModelStateResponseFactory = contexto => new BadRequestObjectResult(new
        {
            mensagem = RespostaValidacao.PrimeiraMensagem(
                contexto.ModelState,
                contexto.ActionDescriptor.Parameters.Select(parametro => parametro.Name))
        });
    });
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// Registra o ApplicationDbContext usando PostgreSQL (via Npgsql) como provedor,
// lendo a string de conexão da configuração (appsettings/variáveis de ambiente).
// Erro passageiro do banco (manutenção do Azure, conexão que caiu) ganha novas tentativas antes de virar 500, menos
// dentro das transações abertas à mão, que seguem como antes (ver EstrategiaRetryForaDeTransacao).
builder.Services.AddDbContext<ApplicationDbContext>(options =>
options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection"),
    npgsql => npgsql.ExecutionStrategy(dependencias => new EstrategiaRetryForaDeTransacao(dependencias))));

var chaveJwt = builder.Configuration["Jwt:ChaveSecreta"]!;

var geminiOptions = new GeminiOptions { ApiKey = builder.Configuration["Gemini:ApiKey"]! };
builder.Services.AddSingleton(geminiOptions);
builder.Services.AddHttpClient<IGeradorDietaIA, GeradorDietaGemini>();
builder.Services.AddScoped<ICalculadoraGastoCalorico, CalculadoraGastoCalorico>();
builder.Services.AddScoped<ICalculadoraPesoTendencia, CalculadoraPesoTendencia>();
builder.Services.AddScoped<ICalculadoraAjusteAdaptativo, CalculadoraAjusteAdaptativo>();
builder.Services.AddScoped<IContextoDietaBuilder, ContextoDietaBuilder>();
builder.Services.AddScoped<IRepositorioDietaIA, RepositorioDietaIA>();
// Plano família, etapa 4: a semana da casa usa o mesmo gerador (a mesma chamada ao Gemini e as mesmas conferências).
builder.Services.AddHttpClient<IGeradorSemanaCasa, GeradorDietaGemini>();
builder.Services.AddScoped<GeracaoSemanaCasa>();

// Envio de email em segundo plano (FilaEmail + ServicoEnvioEmail). Com
// credencial (User Secrets ou Application settings), SMTP do Gmail; sem ela,
// em desenvolvimento o email vai para o log, e fora dele vira só um erro no log.
var emailOptions = builder.Configuration.GetSection(EmailOptions.Secao).Get<EmailOptions>() ?? new EmailOptions();
builder.Services.AddSingleton(emailOptions);
if (emailOptions.Configurado)
{
    builder.Services.AddSingleton<IEnviadorEmail, EnviadorEmailSmtp>();
}
else if (builder.Environment.IsDevelopment())
{
    builder.Services.AddSingleton<IEnviadorEmail, EnviadorEmailLog>();
}
else
{
    builder.Services.AddSingleton<IEnviadorEmail, EnviadorEmailNaoConfigurado>();
}
builder.Services.AddSingleton<FilaEmail>();
builder.Services.AddSingleton<IFilaEmail>(servicos => servicos.GetRequiredService<FilaEmail>());
builder.Services.AddHostedService<ServicoEnvioEmail>();

// "Esqueci minha senha". O endereço do frontend no link do email vem da
// configuração (nunca dos cabeçalhos da requisição): falha logo na subida se
// estiver faltando, em vez de só no primeiro pedido.
if (string.IsNullOrWhiteSpace(builder.Configuration["Frontend:UrlBase"]))
{
    throw new InvalidOperationException("Frontend:UrlBase não configurado.");
}
builder.Services.AddScoped<ServicoRedefinicaoSenha>();
builder.Services.AddRateLimiter(LimitesRequisicoes.Configurar);

// Prazos de guarda (docs/privacidade.md): pedidos de redefinição antigos, conta que nunca aceitou o consentimento e,
// 60 dias depois da publicação, a rotina em texto livre. Uma data da rotina com formato errado falha aqui, na subida,
// em vez de deixar a limpeza da rotina parada sem ninguém ver.
LimpezaRetencao.LerRotinaForaDaTelaEm(builder.Configuration);
builder.Services.AddHostedService<ServicoLimpezaRetencao>();

// IP e protocolo reais do cliente atrás do proxy do App Service (X-Forwarded-*),
// para o limite por IP. O proxy não tem IP fixo conhecido, então as listas de
// proxies confiáveis ficam vazias; com ForwardLimit = 1 (padrão), vale só o
// último IP da lista, o que o próprio App Service acrescenta — um
// X-Forwarded-For forjado pelo cliente fica antes dele e é ignorado.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// Configura a autenticação baseada em JWT Bearer: o servidor valida a assinatura
// do token (com a mesma chave usada para gerá-lo) e a expiração, mas não valida
// issuer/audience pois a API ainda não distingue múltiplos emissores/consumidores.
// Depois disso, ValidacaoSessaoJwt derruba os tokens emitidos antes da última
// troca de senha (e os de usuários que não existem mais).
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(chaveJwt)),
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = true
        };
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async contexto =>
            {
                var banco = contexto.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
                if (!await ValidacaoSessaoJwt.SessaoValidaAsync(contexto.Principal!, banco))
                {
                    contexto.Fail("Sessão encerrada: a senha foi trocada depois do login.");
                }
            }
        };
    });

builder.Services.AddAuthorization();

builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

var app = builder.Build();

// Primeiro de todos: os demais (limite por IP, redirecionamento HTTPS) já
// precisam do IP e do protocolo reais.
app.UseForwardedHeaders();

// Precisa vir antes de qualquer outro middleware, para capturar exceções
// que aconteçam em qualquer ponto do pipeline abaixo (CORS, autenticação,
// controllers).
app.UseExceptionHandler();

// CORS precisa vir antes de autenticação/autorização para que o navegador já
// receba os headers liberando a origem na resposta (inclusive no preflight).
app.UseCors(FrontendCorsPolicy);

// A ordem importa: autenticação (identifica quem é o usuário a partir do token)
// precisa vir antes da autorização (decide se esse usuário pode acessar a rota).
app.UseAuthentication();
app.UseAuthorization();

// Limites das rotas com [EnableRateLimiting]: por IP na redefinição de senha e na entrada (login, Google,
// cadastro), por usuário na troca de alimento (depois da autenticação, que preenche o usuário).
app.UseRateLimiter();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.MapControllers();

app.Run();
