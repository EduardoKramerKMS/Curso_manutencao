using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
 
var builder = WebApplication.CreateBuilder(args);
var connStr = builder.Configuration.GetConnectionString("Escola");   
 
// Login por cookie
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "curso.auth";
        o.Cookie.HttpOnly = true;                                   
        o.Cookie.SameSite = SameSiteMode.Strict;                    
        o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;   
        o.ExpireTimeSpan = TimeSpan.FromHours(8);
        o.SlidingExpiration = true;
        o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
        o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };

        
        o.Events.OnValidatePrincipal = async ctx =>
        {
            var p = ctx.HttpContext.Request.Path;
            if (!p.StartsWithSegments("/api") && !(p.Value ?? "").EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                return;   

            int.TryParse(ctx.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var uid);
            await using var con = new SqlConnection(connStr);
            await con.OpenAsync();
            await using var cmd = new SqlCommand("SELECT Perfil FROM Usuario WHERE Id = @id AND Ativo = 1", con);
            cmd.Parameters.AddWithValue("@id", uid);
            var perfilAtual = (string?)await cmd.ExecuteScalarAsync();

            if (perfilAtual == null || perfilAtual != ctx.Principal?.FindFirst(ClaimTypes.Role)?.Value)
            {
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
    });
    
builder.Services.AddAuthorization();
 
var app = builder.Build();
 
string cs = builder.Configuration.GetConnectionString("Escola")!;
var hasher = new PasswordHasher<string>();
 
// A idade vem da function dbo.fn_CalcularIdade quando o aluno tem DataNascimento;
// se não tem (alunos antigos), usa a Idade gravada na tabela.
const string Colunas = "Id, Nome, COALESCE(dbo.fn_CalcularIdade(DataNascimento), Idade) AS Idade, Serie, Matriculado, DataNascimento";
 
static AlunoDto Ler(SqlDataReader rd) => new(
    rd.GetInt32(0),
    rd.GetString(1),
    rd.IsDBNull(2) ? 0 : rd.GetInt32(2),
    rd.IsDBNull(3) ? "" : rd.GetString(3),
    rd.GetBoolean(4),
    rd.IsDBNull(5) ? null : DateOnly.FromDateTime(rd.GetDateTime(5)).ToString("yyyy-MM-dd"));

// Lê um número inteiro de qualquer tipo numérico do SQL (INT, SMALLINT, DECIMAL...); NULL vira 0
static int Inteiro(SqlDataReader rd, int i) => rd.IsDBNull(i) ? 0 : Convert.ToInt32(rd.GetValue(i));

// Mesma lógica da function fn_CalcularIdade do SQL: desconta 1 ano se ainda não fez aniversário
static int CalcularIdade(DateOnly nasc)
{
    var hoje = DateOnly.FromDateTime(DateTime.Today);
    var idade = hoje.Year - nasc.Year;
    if (nasc > hoje.AddYears(-idade)) idade--;
    return idade;
}

// Converte o texto da tela (yyyy-MM-dd) para o valor do SQL; vazio ou inválido vira NULL
static object ParaSql(string? texto) =>
    DateOnly.TryParse(texto, out var d) ? d.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
 
static string? Validar(AlunoEntrada a)
{
    if (string.IsNullOrWhiteSpace(a.Nome) || a.Nome.Trim().Length < 3) return "Informe o nome completo.";
    if (string.IsNullOrWhiteSpace(a.Serie)) return "Escolha a série.";

    // Se veio data de nascimento, ela manda; senão vale a idade digitada
    if (!string.IsNullOrWhiteSpace(a.DataNascimento))
    {
        if (!DateOnly.TryParse(a.DataNascimento, out var d)) return "Data de nascimento inválida.";
        var idade = CalcularIdade(d);
        if (idade < 5 || idade > 100) return "Data de nascimento fora do esperado (idade entre 5 e 100).";
    }
    else if (a.Idade < 5 || a.Idade > 100) return "Idade entre 5 e 100.";

    return null;
}
 
async Task<SqlConnection> Abrir()
{
    var con = new SqlConnection(cs);
    await con.OpenAsync();
    return con;
}

// Chama a procedure sp_MatricularAluno. Devolve o Id da matrícula ou a mensagem de erro, aqui esta a funciona como uma ponte entre o seu código C# e o banco de dados SQL Server para matricular um aluno em um curso. 
// Em vez de fazer o INSERT direto pelo C#, ela manda o banco executar a Stored Procedure
// sp_MatricularAluno, que já contém toda a lógica de validação (vagas, duplicidade, etc.).
//first procedure
async Task<(int? Id, string? Erro)> Matricular(int alunoId, int cursoId)
{
    try
    {
        await using var con = await Abrir();
        await using var cmd = new SqlCommand("dbo.sp_MatricularAluno", con)
        { CommandType = System.Data.CommandType.StoredProcedure };
        cmd.Parameters.AddWithValue("@AlunoId", alunoId);
        cmd.Parameters.AddWithValue("@CursoId", cursoId);
        await using var rd = await cmd.ExecuteReaderAsync();
        await rd.ReadAsync();
        return (rd.GetInt32(0), null);
    }
    catch (SqlException ex) when (ex.Number is >= 50001 and <= 50004)
    {
        return (null, ex.Message);   // "Curso sem vagas disponíveis." etc.
    }
}

// Como só existe um curso por enquanto, usa o primeiro quando a tela não informa
async Task<int?> CursoPadrao()
{
    await using var con = await Abrir();
    await using var cmd = new SqlCommand("SELECT TOP 1 Id FROM Curso ORDER BY Id", con);
    var r = await cmd.ExecuteScalarAsync();
    return r == null ? null : (int)r;
}
 

if (args.Length == 1 && args[0] == "criar-usuario")
{
    Console.Write("Nome: ");
    var nomeU = Console.ReadLine()?.Trim() ?? "";
    Console.Write("E-mail: ");
    var emailU = (Console.ReadLine() ?? "").Trim().ToLowerInvariant();
    Console.Write("Senha (mínimo 8 caracteres): ");
    var senhaU = Console.ReadLine() ?? "";
    Console.Write("Perfil (Admin ou Funcionario): ");
    var perfilU = Console.ReadLine()?.Trim() == "Admin" ? "Admin" : "Funcionario";
 
    if (nomeU.Length < 3 || !emailU.Contains('@') || senhaU.Length < 8)
    {
        Console.WriteLine("Dados inválidos. Nada foi criado.");
        return;
    }
 
    await using var conU = await Abrir();
    await using var cmdU = new SqlCommand(
        "INSERT INTO Usuario (Nome, Email, SenhaHash, Perfil) VALUES (@n, @e, @h, @p)", conU);
    cmdU.Parameters.AddWithValue("@n", nomeU);
    cmdU.Parameters.AddWithValue("@e", emailU);
    cmdU.Parameters.AddWithValue("@h", hasher.HashPassword("", senhaU));
    cmdU.Parameters.AddWithValue("@p", perfilU);
    try
    {
        await cmdU.ExecuteNonQueryAsync();
        Console.WriteLine("Usuário criado com sucesso.");
    }
    catch (SqlException ex) when (ex.Number is 2601 or 2627)
    {
        Console.WriteLine("Já existe um usuário com esse e-mail.");
    }
    return;
}
 
//  Porteiro: tudo exige login, menos a tela de login e a rota de login 
app.UseAuthentication();
app.UseAuthorization();
 
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path;
    bool logado = ctx.User.Identity?.IsAuthenticated ?? false;
    bool publico = path.Equals("/login.html", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/login", StringComparison.OrdinalIgnoreCase);
 
    if (!logado && !publico)
    {
        if (path.StartsWithSegments("/api")) { ctx.Response.StatusCode = 401; return; }
        if (path.Value!.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.Redirect("/login.html");
            return;
        }
    }
    await next();
});
 
app.UseStaticFiles();   
 

app.MapGet("/", () => Results.Redirect("/login.html"));
 
// ===== LOGIN =====
app.MapPost("/api/login", async (LoginEntrada e, HttpContext ctx) =>
{
    var email = (e.Email ?? "").Trim().ToLowerInvariant();
    string? hash = null;
    int id = 0;
    string nome = "", perfil = "";
 
    await using (var con = await Abrir())
    await using (var cmd = new SqlCommand(
        "SELECT Id, Nome, SenhaHash, Perfil FROM Usuario WHERE Email = @e AND Ativo = 1", con))
    {
        cmd.Parameters.AddWithValue("@e", email);
        await using var rd = await cmd.ExecuteReaderAsync();
        if (await rd.ReadAsync())
        {
            id = rd.GetInt32(0);
            nome = rd.GetString(1);
            hash = rd.GetString(2);
            perfil = rd.GetString(3);
        }
    }
 
    bool ok = hash != null &&
              hasher.VerifyHashedPassword("", hash, e.Senha ?? "") != PasswordVerificationResult.Failed;
 
    if (!ok)
    {
        await Task.Delay(700);   
        return Results.Json("E-mail ou senha incorretos.", statusCode: 401);
    }
 
    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, id.ToString()),
        new(ClaimTypes.Name, nome),
        new(ClaimTypes.Email, email),
        new(ClaimTypes.Role, perfil)
    };
    var principal = new ClaimsPrincipal(
        new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
    return Results.Ok(new { nome, perfil });
});
 
// ===== SAIR =====
app.MapPost("/api/logout", async (HttpContext ctx) =>
{
    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.NoContent();
});
 

app.MapGet("/api/eu", (ClaimsPrincipal u) =>
    Results.Ok(new
    {
        id = u.FindFirst(ClaimTypes.NameIdentifier)?.Value,
        nome = u.Identity!.Name,
        perfil = u.FindFirst(ClaimTypes.Role)?.Value
    }));
 

app.MapPost("/api/usuarios", async (UsuarioEntrada u, ClaimsPrincipal quem) =>
{
    if (!quem.IsInRole("Admin"))
        return Results.Json("Apenas administradores podem cadastrar usuários.", statusCode: 403);
 
    var email = (u.Email ?? "").Trim().ToLowerInvariant();
    if (string.IsNullOrWhiteSpace(u.Nome) || u.Nome.Trim().Length < 3) return Results.BadRequest("Informe o nome.");
    if (!email.Contains('@') || email.Length > 150) return Results.BadRequest("E-mail inválido.");
    if ((u.Senha ?? "").Length < 8) return Results.BadRequest("A senha deve ter pelo menos 8 caracteres.");
    var perfil = u.Perfil == "Admin" ? "Admin" : "Funcionario";
 
    try
    {
        await using var con = await Abrir();
        await using var cmd = new SqlCommand(
            "INSERT INTO Usuario (Nome, Email, SenhaHash, Perfil) VALUES (@n, @e, @h, @p)", con);
        cmd.Parameters.AddWithValue("@n", u.Nome.Trim());
        cmd.Parameters.AddWithValue("@e", email);
        cmd.Parameters.AddWithValue("@h", hasher.HashPassword("", u.Senha!));
        cmd.Parameters.AddWithValue("@p", perfil);
        await cmd.ExecuteNonQueryAsync();
        return Results.Created("/api/usuarios", null);
    }
    catch (SqlException ex) when (ex.Number is 2601 or 2627)
    {
        return Results.Conflict("Já existe um usuário com esse e-mail.");
    }
});
 
// ===== ALUNOS =====
 
// LISTAR
app.MapGet("/api/alunos", async () =>
{
    var lista = new List<AlunoDto>();
    await using var con = await Abrir();
    await using var cmd = new SqlCommand($"SELECT {Colunas} FROM Aluno ORDER BY Nome", con);
    await using var rd = await cmd.ExecuteReaderAsync();
    while (await rd.ReadAsync()) lista.Add(Ler(rd));
    return Results.Ok(lista);
});
 
// BUSCAR UM (usado pela tela de editar)
app.MapGet("/api/alunos/{id:int}", async (int id) =>
{
    await using var con = await Abrir();
    await using var cmd = new SqlCommand($"SELECT {Colunas} FROM Aluno WHERE Id = @id", con);
    cmd.Parameters.AddWithValue("@id", id);
    await using var rd = await cmd.ExecuteReaderAsync();
    return await rd.ReadAsync() ? Results.Ok(Ler(rd)) : Results.NotFound("Aluno não encontrado.");
});
 
// CADASTRAR
// Agora a matrícula é criada pela procedure sp_MatricularAluno (valida vagas e duplicidade)
app.MapPost("/api/alunos", async (AlunoEntrada a) =>
{
    var erro = Validar(a);
    if (erro != null) return Results.BadRequest(erro);

    // 1) cadastra o aluno sempre como NÃO matriculado (quem marca é a procedure)
    //    Se veio DataNascimento, a Idade gravada é calculada pela function fn_CalcularIdade
    int novoId;
    await using (var con = await Abrir())
    await using (var cmd = new SqlCommand(@"
        INSERT INTO Aluno (Nome, Idade, Serie, DataNascimento, Matriculado)
        OUTPUT INSERTED.Id
        VALUES (@nome, COALESCE(dbo.fn_CalcularIdade(@dn), @idade), @serie, @dn, 0)", con))
    {
        cmd.Parameters.AddWithValue("@nome", a.Nome.Trim());
        cmd.Parameters.AddWithValue("@idade", a.Idade);
        cmd.Parameters.AddWithValue("@serie", a.Serie);
        cmd.Parameters.Add("@dn", System.Data.SqlDbType.Date).Value = ParaSql(a.DataNascimento);
        novoId = (int)(await cmd.ExecuteScalarAsync())!;
    }

    // 2) se marcou "matriculado", cria a matrícula pela procedure 
    //Aqui ela cria a matriucla por aqui evitando que o aluno fique cadastrado mas sem matrícula, caso dê erro na matrícula
    if (a.Matriculado)
    {
        var cursoId = a.CursoId ?? await CursoPadrao();
        var erroMat = cursoId == null
            ? "Nenhum curso cadastrado."
            : (await Matricular(novoId, cursoId.Value)).Erro;

        if (erroMat != null)
        {
            // desfaz o cadastro para não sobrar aluno "pela metade"
            await using var con = await Abrir();
            await using var del = new SqlCommand("DELETE FROM Aluno WHERE Id = @id", con);
            del.Parameters.AddWithValue("@id", novoId);
            await del.ExecuteNonQueryAsync();
            return Results.BadRequest(erroMat);
        }
    }

    return Results.Created($"/api/alunos/{novoId}", new { id = novoId });
});
 
// EDITAR
// Se a tela não enviar a data, a DataNascimento que já estava gravada é mantida (não é apagada)
app.MapPut("/api/alunos/{id:int}", async (int id, AlunoEntrada a) =>
{
    var erro = Validar(a);
    if (erro != null) return Results.BadRequest(erro);
 
    await using var con = await Abrir();
    await using var cmd = new SqlCommand(@"
        UPDATE Aluno
        SET Nome = @nome,
            Idade = COALESCE(dbo.fn_CalcularIdade(COALESCE(@dn, DataNascimento)), @idade),
            Serie = @serie,
            DataNascimento = COALESCE(@dn, DataNascimento),
            Matriculado = @mat
        WHERE Id = @id", con);
    cmd.Parameters.AddWithValue("@id", id);
    cmd.Parameters.AddWithValue("@nome", a.Nome.Trim());
    cmd.Parameters.AddWithValue("@idade", a.Idade);
    cmd.Parameters.AddWithValue("@serie", a.Serie);
    cmd.Parameters.AddWithValue("@mat", a.Matriculado);
    cmd.Parameters.Add("@dn", System.Data.SqlDbType.Date).Value = ParaSql(a.DataNascimento);
    int linhas = await cmd.ExecuteNonQueryAsync();
    return linhas == 0 ? Results.NotFound("Aluno não encontrado.") : Results.NoContent();
});
 
// EXCLUIR
app.MapDelete("/api/alunos/{id:int}", async (int id) =>
{
    try
    {
        await using var con = await Abrir();
        await using var cmd = new SqlCommand("DELETE FROM Aluno WHERE Id = @id", con);
        cmd.Parameters.AddWithValue("@id", id);
        int linhas = await cmd.ExecuteNonQueryAsync();
        return linhas == 0 ? Results.NotFound("Aluno não encontrado.") : Results.NoContent();
    }
    catch (SqlException ex) when (ex.Number == 547)   // chave estrangeira
    {
        return Results.Conflict("Este aluno tem matrículas e não pode ser excluído.");
    }
});
 
// INÍCIO: números dos cards + alunos recentes
app.MapGet("/api/inicio", async () =>
{
    await using var con = await Abrir();
 
    int total = 0, matriculados = 0;
    await using (var cmd = new SqlCommand(@"
        SELECT COUNT(*),
               COALESCE(SUM(CASE WHEN Matriculado = 1 THEN 1 ELSE 0 END), 0)
        FROM Aluno", con))
    await using (var rd = await cmd.ExecuteReaderAsync())
    {
        if (await rd.ReadAsync())
        {
            total = rd.GetInt32(0);
            matriculados = rd.GetInt32(1);
        }
    }
 
    var recentes = new List<AlunoRecente>();
    await using (var cmd = new SqlCommand(
        "SELECT TOP 5 Nome, Serie, Matriculado FROM Aluno ORDER BY Id DESC", con))
    await using (var rd = await cmd.ExecuteReaderAsync())
    {
        while (await rd.ReadAsync())
            recentes.Add(new AlunoRecente(
                rd.GetString(0),
                rd.IsDBNull(1) ? "" : rd.GetString(1),
                rd.GetBoolean(2)));
    }
 
    return Results.Ok(new InicioDto(
        new ResumoDto(total, matriculados, total - matriculados),
        recentes));
});

app.MapGet("/api/usuarios", async (ClaimsPrincipal quem) =>
{
    if (!quem.IsInRole("Admin"))
        return Results.Json("Apenas administradores podem consultar usuários.", statusCode: 403);

    var lista = new List<UsuarioDto>();
    await using var con = await Abrir();
    await using var cmd = new SqlCommand(
        "SELECT Id, Nome, Email, Perfil, Ativo, CriadoEm FROM Usuario ORDER BY Nome", con);
    await using var rd = await cmd.ExecuteReaderAsync();
    while (await rd.ReadAsync())
        lista.Add(new UsuarioDto(
            rd.GetInt32(0), rd.GetString(1), rd.GetString(2), rd.GetString(3), rd.GetBoolean(4),
            DateTime.SpecifyKind(rd.GetDateTime(5), DateTimeKind.Utc)));   // data gravada em UTC
    return Results.Ok(lista);
});


app.MapDelete("/api/usuarios/{id:int}", async (int id, ClaimsPrincipal quem) =>
{
    if (!quem.IsInRole("Admin"))
        return Results.Json("Apenas administradores podem excluir usuários.", statusCode: 403);

    if (quem.FindFirst(ClaimTypes.NameIdentifier)?.Value == id.ToString())
        return Results.BadRequest("Você não pode excluir o seu próprio usuário.");

    await using var con = await Abrir();
    
    await using var cmd = new SqlCommand(@"
        DELETE FROM Usuario
        WHERE Id = @id
          AND NOT (Perfil = 'Admin' AND Ativo = 1
                   AND (SELECT COUNT(*) FROM Usuario WHERE Perfil = 'Admin' AND Ativo = 1) <= 1)", con);
    cmd.Parameters.AddWithValue("@id", id);
    if (await cmd.ExecuteNonQueryAsync() > 0) return Results.NoContent();

 
    await using var chk = new SqlCommand("SELECT COUNT(*) FROM Usuario WHERE Id = @id", con);
    chk.Parameters.AddWithValue("@id", id);
    return (int)(await chk.ExecuteScalarAsync())! == 0
        ? Results.NotFound("Usuário não encontrado.")
        : Results.Conflict("Não é possível excluir o último administrador.");
});
// ===== PRESENÇA =====
app.MapGet("/api/cursos", async () =>
{
    var lista = new List<CursoDto>();
    await using var con = await Abrir();
    await using var cmd = new SqlCommand("SELECT Id, Nome FROM Curso ORDER BY Nome", con);
    await using var rd = await cmd.ExecuteReaderAsync();
    while (await rd.ReadAsync()) lista.Add(new CursoDto(rd.GetInt32(0), rd.GetString(1)));
    return Results.Ok(lista);
});

app.MapGet("/api/cursos/{id:int}/aulas", async (int id) =>
{
    var lista = new List<AulaDto>();
    await using var con = await Abrir();
    await using var cmd = new SqlCommand(
        "SELECT Id, DataAula, Tema FROM Aula WHERE CursoId = @c ORDER BY DataAula DESC", con);
    cmd.Parameters.AddWithValue("@c", id);
    await using var rd = await cmd.ExecuteReaderAsync();
    while (await rd.ReadAsync())
        lista.Add(new AulaDto(rd.GetInt32(0),
            DateOnly.FromDateTime(rd.GetDateTime(1)).ToString("yyyy-MM-dd"),
            rd.IsDBNull(2) ? "" : rd.GetString(2)));
    return Results.Ok(lista);
});

app.MapPost("/api/cursos/{id:int}/aulas", async (int id, AulaEntrada a) =>
{
    if (!DateOnly.TryParse(a.Data, out var data)) return Results.BadRequest("Informe a data da aula.");
    if ((a.Tema ?? "").Trim().Length > 100) return Results.BadRequest("O tema pode ter no máximo 100 caracteres.");

    try
    {
        await using var con = await Abrir();
        await using var cmd = new SqlCommand(
            "INSERT INTO Aula (CursoId, DataAula, Tema) OUTPUT INSERTED.Id VALUES (@c, @d, @t)", con);
        cmd.Parameters.AddWithValue("@c", id);
        cmd.Parameters.AddWithValue("@d", data.ToDateTime(TimeOnly.MinValue));
        cmd.Parameters.AddWithValue("@t", string.IsNullOrWhiteSpace(a.Tema) ? (object)DBNull.Value : a.Tema.Trim());
        int novoId = (int)(await cmd.ExecuteScalarAsync())!;
        return Results.Created($"/api/aulas/{novoId}", new { id = novoId });
    }
    catch (SqlException ex) when (ex.Number == 547)   // curso não existe
    {
        return Results.NotFound("Curso não encontrado.");
    }
});


app.MapGet("/api/aulas/{id:int}/presencas", async (int id) =>
{
    var lista = new List<PresencaDto>();
    await using var con = await Abrir();
    await using var cmd = new SqlCommand(@"
        SELECT m.Id, al.Nome, p.Presente
        FROM Aula a
        JOIN Matricula m ON m.CursoId = a.CursoId
        JOIN Aluno al ON al.Id = m.AlunoId
        LEFT JOIN Presenca p ON p.AulaId = a.Id AND p.MatriculaId = m.Id
        WHERE a.Id = @id
        ORDER BY al.Nome", con);
    cmd.Parameters.AddWithValue("@id", id);
    await using var rd = await cmd.ExecuteReaderAsync();
    while (await rd.ReadAsync())
        lista.Add(new PresencaDto(rd.GetInt32(0), rd.GetString(1),
            rd.IsDBNull(2) ? null : rd.GetBoolean(2)));
    return Results.Ok(lista);
});


app.MapPut("/api/aulas/{id:int}/presencas", async (int id, List<PresencaEntrada> itens) =>
{
    if (itens.Count == 0) return Results.BadRequest("Nenhum aluno para registrar.");

    await using var con = await Abrir();
    await using var tx = con.BeginTransaction();
    try
    {
        foreach (var i in itens)
        {
            await using var cmd = new SqlCommand(@"
                IF EXISTS (SELECT 1 FROM Aula a JOIN Matricula m ON m.CursoId = a.CursoId
                           WHERE a.Id = @aula AND m.Id = @mat)
                BEGIN
                    UPDATE Presenca SET Presente = @p WHERE AulaId = @aula AND MatriculaId = @mat;
                    IF @@ROWCOUNT = 0
                        INSERT INTO Presenca (AulaId, MatriculaId, Presente) VALUES (@aula, @mat, @p);
                END
                ELSE
                    THROW 50002, 'Matrícula fora do curso da aula.', 1;", con, tx);
            cmd.Parameters.AddWithValue("@aula", id);
            cmd.Parameters.AddWithValue("@mat", i.MatriculaId);
            cmd.Parameters.AddWithValue("@p", i.Presente);
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
        return Results.NoContent();
    }
    catch (SqlException ex) when (ex.Number == 50002)
    {
        await tx.RollbackAsync();
        return Results.BadRequest("Há aluno que não pertence ao curso desta aula.");
    }
});

// ===== VAGAS (view vw_VagasCurso) =====
//entregar ao front-end um painel resumido com a lotação de cada curso (quantas vagas existem no total, quantos alunos já estão matriculados e quantas vagas ainda sobram).
//Ela retorna uma lista de objetos VagasDto, cada um representando um curso com suas informações de vagas e matrículas.
app.MapGet("/api/cursos/vagas", async () =>
{
    var lista = new List<VagasDto>();
    await using var con = await Abrir();
    await using var cmd = new SqlCommand(@"
        SELECT CursoId, Curso, CargaHoraria, Vagas, Matriculados, VagasLivres
        FROM dbo.vw_VagasCurso ORDER BY Curso", con);
    await using var rd = await cmd.ExecuteReaderAsync();
    while (await rd.ReadAsync())
        lista.Add(new VagasDto(Inteiro(rd, 0), rd.GetString(1),
            Inteiro(rd, 2), Inteiro(rd, 3), Inteiro(rd, 4), Inteiro(rd, 5)));
    return Results.Ok(lista);
});

// ===== FREQUÊNCIA (view vw_FrequenciaAluno) =====
//para entregar um boletim completo de presença de todos os alunos matriculados em um curso específico.
// Para isso que serve essa view, que calcula a frequência de cada aluno com base nas presenças e faltas registradas nas aulas do curso. A rota retorna uma lista de objetos FrequenciaDto, cada um representando um aluno com suas informações de frequência.
app.MapGet("/api/cursos/{id:int}/frequencia", async (int id) =>
{
    var lista = new List<FrequenciaDto>();
    await using var con = await Abrir();
    await using var cmd = new SqlCommand(@"
        SELECT MatriculaId, Aluno, Serie, TotalAulas, Presencas, Faltas, PercentualPresenca
        FROM dbo.vw_FrequenciaAluno WHERE CursoId = @c ORDER BY Aluno", con);
    cmd.Parameters.AddWithValue("@c", id);
    await using var rd = await cmd.ExecuteReaderAsync();
    while (await rd.ReadAsync())
        lista.Add(new FrequenciaDto(rd.GetInt32(0), rd.GetString(1),
            rd.IsDBNull(2) ? "" : rd.GetString(2),
            Inteiro(rd, 3), Inteiro(rd, 4), Inteiro(rd, 5), rd.GetDecimal(6)));
    return Results.Ok(lista);
});

// ===== MATRICULAR (procedure sp_MatricularAluno) =====
// edido do front-end para vincular um aluno a um curso e delega o trabalho pesado para a procedure
//procedure
app.MapPost("/api/matriculas", async (MatriculaEntrada m) =>
{
    var (id, erro) = await Matricular(m.AlunoId, m.CursoId);
    return erro != null
        ? Results.BadRequest(erro)
        : Results.Created($"/api/matriculas/{id}", new { id });
}); 


// ===== BAIXA FREQUÊNCIA (procedure sp_AlunosBaixaFrequencia) =====
//procedure
//Essa rota serve para gerar uma lista de alerta com os alunos que estão faltando demais em um determinado curso: 
//ultima procedure, que chama a procedure sp_AlunosBaixaFrequencia, que retorna os alunos com baixa frequência em um curso específico.
app.MapGet("/api/cursos/{id:int}/baixa-frequencia", async (int id, decimal? minimo) =>
{
    var lista = new List<BaixaFrequenciaDto>();
    await using var con = await Abrir();
    await using var cmd = new SqlCommand("dbo.sp_AlunosBaixaFrequencia", con)
    { CommandType = System.Data.CommandType.StoredProcedure };
    cmd.Parameters.AddWithValue("@CursoId", id);
    if (minimo.HasValue) cmd.Parameters.AddWithValue("@MinimoPercentual", minimo.Value);
    await using var rd = await cmd.ExecuteReaderAsync();
    while (await rd.ReadAsync())
        lista.Add(new BaixaFrequenciaDto(rd.GetString(0),
            rd.IsDBNull(1) ? "" : rd.GetString(1),
            Inteiro(rd, 2), Inteiro(rd, 3), Inteiro(rd, 4), rd.GetDecimal(5)));
    return Results.Ok(lista);
});

app.Run();
 

 
record AlunoDto(int Id, string Nome, int Idade, string Serie, bool Matriculado, string? DataNascimento = null);
record AlunoEntrada(string Nome, int Idade, string Serie, bool Matriculado, int? CursoId = null, string? DataNascimento = null);
record ResumoDto(int Total, int Matriculados, int NaoMatriculados);
record AlunoRecente(string Nome, string Serie, bool Matriculado);
record InicioDto(ResumoDto Resumo, List<AlunoRecente> Recentes);
record LoginEntrada(string Email, string Senha);
record UsuarioEntrada(string Nome, string Email, string Senha, string Perfil);
record UsuarioDto(int Id, string Nome, string Email, string Perfil, bool Ativo, DateTime CriadoEm);
record CursoDto(int Id, string Nome);
record AulaDto(int Id, string DataAula, string Tema);
record AulaEntrada(string Data, string? Tema);
record PresencaDto(int MatriculaId, string Aluno, bool? Presente);
record PresencaEntrada(int MatriculaId, bool Presente);
record MatriculaEntrada(int AlunoId, int CursoId);
record VagasDto(int CursoId, string Curso, int CargaHoraria, int Vagas, int Matriculados, int VagasLivres);
record FrequenciaDto(int MatriculaId, string Aluno, string Serie, int TotalAulas, int Presencas, int Faltas, decimal PercentualPresenca);
record BaixaFrequenciaDto(string Aluno, string Serie, int TotalAulas, int Presencas, int Faltas, decimal PercentualPresenca);