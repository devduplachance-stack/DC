using DuplaChance.Identidade;

namespace DuplaChance.Tests;

/// <summary>Celular e endereco validos para os cadastros dos testes (obrigatorios no cadastro).</summary>
public static class ContatoTeste
{
    public const string Celular = "(11) 91234-5678";
    public static readonly EnderecoCadastro Endereco = new("01310-100", "Avenida Paulista", "1000", "Apto 12", "Bela Vista", "São Paulo", "SP");
}
