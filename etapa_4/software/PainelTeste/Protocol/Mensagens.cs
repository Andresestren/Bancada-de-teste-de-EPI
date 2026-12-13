using System.Text.Json.Serialization;

namespace PainelTeste.Protocol;

/// <summary>
/// A telemetria rápida, cinco vezes por segundo.
/// </summary>
/// <remarks>
/// Duas classes, e não uma com campos opcionais. A diferença importa: com
/// campos opcionais, esquecer de alimentar um deles não dá erro em lugar
/// nenhum — o campo simplesmente fica em zero para sempre, e descobrir isso
/// custa um ensaio. Com duas classes fechadas, cada campo pertence a exatamente
/// uma, e o validador consegue cobrar que todas as duas sejam consumidas.
///
/// O critério da divisão não é importância, é o que se perde entre duas
/// leituras. Aqui vive o que o programa USA PARA DECIDIR — a força, que é a
/// medição; a posição, que diz quando a fase do ensaio terminou; as travas, que
/// derrubam a amostra — e o que descreve evento curto demais para 1 Hz: a carga
/// do StallGuard durante a busca do batente, e o andamento da tara.
///
/// Encurtar esta linha foi o ponto todo: a perda do enlace é por pacote USB, e
/// uma linha de 632 bytes atravessa dez pacotes enquanto uma de 210 atravessa
/// quatro.
/// </remarks>
public class TelemetriaRapida
{
    [JsonPropertyName("tp")]  public int  Tipo  { get; set; }

    // A medição
    [JsonPropertyName("forca")] public double Forca    { get; set; }
    [JsonPropertyName("massa")] public double Massa    { get; set; }
    [JsonPropertyName("sat")]   public int    Saturado { get; set; }

    // O eixo: é por ele que o ensaio sabe quando a fase terminou
    [JsonPropertyName("pos")]  public int Posicao     { get; set; }
    [JsonPropertyName("dest")] public int Destino     { get; set; }
    [JsonPropertyName("mov")]  public int Movendo     { get; set; }
    [JsonPropertyName("sps")]  public int Velocidade  { get; set; }
    [JsonPropertyName("mot")]  public int MotorLigado { get; set; }

    // As travas que derrubam a amostra
    [JsonPropertyName("refok")]   public int OrigemValida { get; set; }
    [JsonPropertyName("susp")]    public int Suspeita     { get; set; }
    [JsonPropertyName("poson")]   public int PosicoesOk   { get; set; }
    [JsonPropertyName("mstepok")] public int MicrostepOk  { get; set; }

    // Eventos curtos demais para 1 Hz
    [JsonPropertyName("rot")]     public int RotinaEstado  { get; set; }
    [JsonPropertyName("tarando")] public int Tarando       { get; set; }
    [JsonPropertyName("tarapct")] public int TaraProgresso { get; set; }
    [JsonPropertyName("sg")]      public int Carga         { get; set; }
    [JsonPropertyName("sgok")]    public int CargaValida   { get; set; }
    [JsonPropertyName("tstep")]   public int PeriodoPasso  { get; set; }
    [JsonPropertyName("diag")]    public int Disparo       { get; set; }
}

/// <summary>
/// A telemetria lenta, uma vez por segundo.
/// </summary>
/// <remarks>
/// O que muda devagar, ou o que só se olha de vez em quando. Medido em 5.884
/// quadros de um registro real: a configuração inteira muda em 1,5 % dos
/// quadros, e os barramentos mudam em todos — mas no último dígito, que é
/// ruído e não informação.
///
/// Os barramentos vêm com mínimo e máximo da janela, e é isso que torna 1 Hz
/// melhor do que os 5 Hz de antes, não pior. Afundamento de tensão sob carga
/// dura milissegundos: mandar a leitura instantânea cinco vezes por segundo
/// nunca pegou isso, só dava a impressão de estar olhando.
///
/// Os botões também não perdem nada a 1 Hz, porque a placa conta os apertos e
/// manda o contador. O que se perde é só o "apertado neste instante".
/// </remarks>
public class TelemetriaLenta
{
    [JsonPropertyName("tp")]    public int  Tipo            { get; set; }
    [JsonPropertyName("pul")]   public int  Pulados         { get; set; }

    // Diagnóstico da célula
    [JsonPropertyName("cal")]   public int Calibrada   { get; set; }
    [JsonPropertyName("desc")]  public int Descartadas { get; set; }
    [JsonPropertyName("peso")]  public int Peso        { get; set; }
    [JsonPropertyName("bruto")] public int PesoBruto   { get; set; }
    [JsonPropertyName("conv")]  public int Conversoes  { get; set; }

    // Barramentos, com o pico de corrente da janela
    [JsonPropertyName("v24")]   public double Tensao24     { get; set; }
    [JsonPropertyName("p24")]   public double Potencia24   { get; set; }
    [JsonPropertyName("i24ma")] public double Corrente24Ma { get; set; }
    [JsonPropertyName("i24mx")] public double Corrente24Max { get; set; }

    [JsonPropertyName("v5")]    public double Tensao5     { get; set; }
    [JsonPropertyName("p5")]    public double Potencia5   { get; set; }
    [JsonPropertyName("i5ma")]  public double Corrente5Ma { get; set; }
    [JsonPropertyName("i5mx")]  public double Corrente5Max { get; set; }

    // Ambiente
    [JsonPropertyName("temp")] public double Temperatura { get; set; }
    [JsonPropertyName("umid")] public double Umidade     { get; set; }
    [JsonPropertyName("pres")] public double Pressao     { get; set; }

    // Driver
    [JsonPropertyName("tmc")]    public int DriverOk           { get; set; }
    [JsonPropertyName("terr")]   public int DriverFalha        { get; set; }
    [JsonPropertyName("mstep")]  public int Microstep          { get; set; }
    [JsonPropertyName("ma")]     public int CorrenteMa         { get; set; }
    [JsonPropertyName("corref")] public int CorrenteReferencia { get; set; }
    [JsonPropertyName("sgt")]    public int CargaLimiar        { get; set; }
    [JsonPropertyName("sglv")]   public int CargaLivre         { get; set; }
    [JsonPropertyName("sgerr")]  public int ErrosLeitura       { get; set; }

    // Rotina e botões
    [JsonPropertyName("rfez")] public int    CiclosFeitos    { get; set; }
    [JsonPropertyName("rtot")] public int    CiclosTotal     { get; set; }
    [JsonPropertyName("btn")]  public int    Botoes          { get; set; }
    [JsonPropertyName("bc")]   public int[]? ContagemBotoes  { get; set; }

    // Limites e posições gravadas
    [JsonPropertyName("inv")]   public int Invertido   { get; set; }
    [JsonPropertyName("pson")]  public int PisoAtivo   { get; set; }
    [JsonPropertyName("piso")]  public int Piso        { get; set; }
    [JsonPropertyName("tton")]  public int TetoAtivo   { get; set; }
    [JsonPropertyName("teto")]  public int Teto        { get; set; }
    [JsonPropertyName("afast")] public int PosAfastada { get; set; }
    [JsonPropertyName("medic")] public int PosMedicao  { get; set; }
}

/// <summary>
/// Confirmação de comando devolvida pela placa.
/// </summary>
public class Confirmacao
{
    [JsonPropertyName("ack")] public string? Comando { get; set; }
    [JsonPropertyName("ok")]  public bool    Ok      { get; set; }
    [JsonPropertyName("err")] public string? Erro    { get; set; }

    /// <summary>Como uma rotina terminou, quando terminou bem.</summary>
    /// <remarks>
    /// Só no aviso de fim de rotina ({"ack":"rotina"}), que a placa manda sem
    /// ser perguntada. Quando a rotina falha, o motivo vem em
    /// <see cref="Erro"/>, como em qualquer recusa.
    /// </remarks>
    [JsonPropertyName("res")] public string? Resultado { get; set; }

    [JsonPropertyName("fw")]  public string? Firmware { get; set; }
    [JsonPropertyName("hw")]  public string? Hardware { get; set; }

    /// <summary>Escala apurada na calibração, em contagens por grama.</summary>
    [JsonPropertyName("escala")] public double? Escala { get; set; }

    /// <summary>Contagens correspondentes à massa nula.</summary>
    [JsonPropertyName("zero")]   public int?    Zero   { get; set; }

    /// <summary>Corrente de regime confirmada pela placa, em miliamperes.</summary>
    [JsonPropertyName("ma")]     public int?  Corrente { get; set; }

    /// <summary>Versão do silício do driver, devolvida no teste de comunicação.</summary>
    [JsonPropertyName("versao")] public int?  Versao   { get; set; }

    /// <summary>
    /// Escala do mecanismo, em passos por milímetro.
    /// </summary>
    /// <remarks>
    /// Vem da placa, onde é constante de compilação — consequência do motor,
    /// do microstep e do passo do fuso. Tê-la também como ajuste no PC criava
    /// dois lugares com o mesmo número, e um desacordo entre eles não
    /// apareceria na tela, só na bancada.
    /// </remarks>
    [JsonPropertyName("passosmm")] public double? PassosPorMm { get; set; }

    /// <summary>Curso mecânico útil do fuso, em milímetros.</summary>
    [JsonPropertyName("cursomm")]  public double? CursoMm     { get; set; }

    /// <summary>Divisão de microstep que a escala acima pressupõe.</summary>
    /// <remarks>
    /// Anda junto com os passos por milímetro porque um não vale sem o outro:
    /// a conta só descreve o mecanismo se o chip estiver nesta divisão.
    /// </remarks>
    [JsonPropertyName("mstep")]    public int?    Microstep   { get; set; }

    // O ping também traz txbuf, heap e heapmin, e a confirmação de "pos" traz
    // as duas posições. O programa não lê nenhum deles — as posições chegam
    // pela telemetria lenta — e eles ficam na placa para quem conversa com ela
    // por um monitor serial.
}
