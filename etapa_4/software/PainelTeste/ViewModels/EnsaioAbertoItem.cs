using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PainelTeste.Modelo;

namespace PainelTeste.ViewModels;

/// <summary>
/// Um ensaio em andamento na lista da identificação, com as suas duas ações.
/// </summary>
/// <remarks>
/// Os comandos moram no item, e não na tela, para o molde da lista ligar direto
/// neles. A alternativa — subir do item até a tela pela árvore visual — funciona,
/// mas é uma ligação que o conferidor de bindings não consegue seguir, e um nome
/// errado ali só apareceria como um botão que não faz nada.
/// </remarks>
public sealed partial class EnsaioAbertoItem : ObservableObject
{
    public EnsaioAbertoItem(ResumoEnsaioAberto resumo,
                            Action<ResumoEnsaioAberto> continuar,
                            Action<ResumoEnsaioAberto> descartar)
    {
        Resumo           = resumo;
        ContinuarCommand = new RelayCommand(() => continuar(resumo));
        DescartarCommand = new RelayCommand(() => descartar(resumo));
    }

    public ResumoEnsaioAberto Resumo { get; }

    public string Titulo         => Resumo.Titulo;
    public string Detalhe        => Resumo.Detalhe;
    public string TextoContinuar => Resumo.TextoContinuar;

    public IRelayCommand ContinuarCommand { get; }
    public IRelayCommand DescartarCommand { get; }

    /// <summary>A bancada está em condição de retomar este ensaio agora.</summary>
    /// <remarks>
    /// Botão desabilitado em vez de clique recusado, como o Iniciar: o aviso
    /// do que falta já está na tela, logo acima da lista.
    /// </remarks>
    [ObservableProperty] private bool _podeContinuar;
}
