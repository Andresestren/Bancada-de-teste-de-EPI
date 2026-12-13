using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PainelTeste.Modelo;

/// <summary>
/// Uma leitura analógica com a faixa aceitável desenhada junto.
/// </summary>
/// <remarks>
/// Existe para cumprir estruturalmente uma exigência da ANSI/ISA-101: todo
/// valor analógico aparece com a faixa normal marcada. Número sozinho obriga o
/// operador a lembrar de cor qual é a faixa boa, e é assim que um valor fora de
/// especificação passa batido.
///
/// Fazer disso uma classe, e não quatro blocos parecidos no XAML, tem uma
/// consequência prática: a faixa passa a ser obrigatória. Não dá para esquecer
/// de desenhar a de um medidor novo, porque quem desenha é o modelo.
///
/// As posições saem em pixels, não em fração, porque o Avalonia não posiciona
/// por porcentagem dentro de um Canvas. A trilha tem largura fixa.
/// </remarks>
public sealed partial class Medidor : ObservableObject
{
    /// <summary>Largura da trilha, em pixels.</summary>
    public const double LARGURA = 200;

    private readonly double _escalaMin;
    private readonly double _escalaMax;
    private readonly string _formato;

    /// <param name="escalaMin">Início da trilha, que é o alcance do instrumento.</param>
    /// <param name="escalaMax">Fim da trilha.</param>
    /// <param name="faixaMin">Início da faixa aceitável, marcada em tom mais claro.</param>
    /// <param name="faixaMax">Fim da faixa aceitável.</param>
    public Medidor(string titulo, string unidade, string formato,
                   double escalaMin, double escalaMax,
                   double faixaMin, double faixaMax)
    {
        _titulo = titulo;
        Unidade = unidade;

        _formato   = formato;
        _escalaMin = escalaMin;
        _escalaMax = escalaMax;

        _faixaMin = faixaMin;
        _faixaMax = faixaMax;
    }

    /// <summary>
    /// Rótulo do medidor.
    /// </summary>
    /// <remarks>
    /// Pode mudar em serviço, e um medidor precisa disso: o da posição do eixo
    /// mostra distância do prato quando o prato é conhecido e posição desde a
    /// origem quando não é. São grandezas diferentes, e trocar o número sem
    /// trocar o rótulo seria a pior saída possível.
    /// </remarks>
    [ObservableProperty] private string _titulo;

    public string Unidade { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoValor))]
    [NotifyPropertyChangedFor(nameof(Ponteiro))]
    [NotifyPropertyChangedFor(nameof(ForaDaFaixa))]
    private double _valor;

    /// <summary>
    /// Início da faixa aceitável. Pode ser redefinido depois de construído.
    /// </summary>
    /// <remarks>
    /// O curso do eixo só é conhecido depois de marcado na bancada, e a faixa
    /// de força esperada depende do protetor. Os dois chegam dos ajustes, já
    /// com o medidor na tela.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FaixaEsquerda))]
    [NotifyPropertyChangedFor(nameof(FaixaLargura))]
    [NotifyPropertyChangedFor(nameof(ForaDaFaixa))]
    private double _faixaMin;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FaixaEsquerda))]
    [NotifyPropertyChangedFor(nameof(FaixaLargura))]
    [NotifyPropertyChangedFor(nameof(ForaDaFaixa))]
    private double _faixaMax;

    public string TextoValor => Valor.ToString(_formato);

    /// <summary>Onde o ponteiro fica na trilha, em pixels.</summary>
    public double Ponteiro => EmPixels(Valor);

    public double FaixaEsquerda => EmPixels(FaixaMin);

    public double FaixaLargura =>
        Math.Max(0, EmPixels(FaixaMax) - EmPixels(FaixaMin));

    /// <summary>
    /// O valor saiu da faixa aceitável.
    /// </summary>
    /// <remarks>
    /// É daqui que sai o aviso de desvio da tela de operação, e é a única coisa
    /// do programa que faz cor aparecer.
    /// </remarks>
    public bool ForaDaFaixa => Valor < FaixaMin || Valor > FaixaMax;

    public void DefinirFaixa(double minimo, double maximo)
    {
        FaixaMin = minimo;
        FaixaMax = maximo;
    }

    private double EmPixels(double v)
    {
        if (_escalaMax <= _escalaMin) return 0;

        var fracao = (v - _escalaMin) / (_escalaMax - _escalaMin);
        return Math.Clamp(fracao, 0, 1) * LARGURA;
    }
}
