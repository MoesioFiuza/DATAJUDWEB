namespace DataWeb.Services;

public class ProcessamentoOptions
{
    public int MaxCnjsApi { get; set; } = 500;
    public int Paralelismo { get; set; } = 20;
    public int MaxConcorrencia { get; set; } = 2;
    /// <summary>Timeout HTTP por consulta ao DataJud (segundos).</summary>
    public int HttpTimeoutSeconds { get; set; } = 90;
    /// <summary>Timeout total de um job JSON (minutos). Estouro marca erro em vez de ficar processando.</summary>
    public int JobTimeoutMinutes { get; set; } = 30;
}
