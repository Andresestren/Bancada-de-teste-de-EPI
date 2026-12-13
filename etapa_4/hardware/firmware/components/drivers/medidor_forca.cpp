#include "medidor_forca.hpp"

#include <cstdlib>

MedidorForca::MedidorForca(ADS1232 &adc)
  : adc_(adc)
{
}

void MedidorForca::begin(void)
{
  adc_.begin();

  nvs_.abrir(ESPACO, true);
  zero_   = nvs_.ler_i32("zero", 0);
  escala_ = nvs_.ler_float("escala", 0.0f);
  valida_ = nvs_.ler_bool("valida", false);
  nvs_.fechar();
}

void MedidorForca::salvar_(void)
{
  nvs_.abrir(ESPACO, false);
  nvs_.gravar_i32("zero", zero_);
  nvs_.gravar_float("escala", escala_);
  nvs_.gravar_bool("valida", valida_);
  nvs_.fechar();
}

void MedidorForca::recalcular_(void)
{
  if (!valida_ || escala_ == 0.0f)
  {
    gramas_ = 0.0f;
    return;
  }

  gramas_ = (float)(contagens_ - zero_) / escala_;
}

bool MedidorForca::atualizar(void)
{
  if (!adc_.is_ready()) return false;

  const int32_t bruto = adc_.read_raw();
  const uint32_t u = (uint32_t)bruto & 0xFFFFFF;

  // Valores nos extremos da escala nao correspondem a medicao alguma: 0xFFFFFF
  // e 0x000000 aparecem quando os pulsos encontram a linha em repouso, e as
  // extremidades indicam entrada saturada. Alimentar o filtro com eles
  // contaminaria a media por toda a janela.
  if (u == 0xFFFFFF || u == 0x000000)
  {
    descartadas_++;
    return false;
  }

  contagens_ = adc_.filtrar_valor(bruto);
  recalcular_();

  // A tara em segundo plano e alimentada aqui, com o valor CRU.
  //
  // Cru, e nao filtrado, porque o filtro e uma media movel: amostras vizinhas
  // sairiam parecidas uma com a outra por construcao, o espalhamento apareceria
  // menor do que e, e a deteccao de ponto fora do padrao passaria a rejeitar
  // ruido normal. Quem promedia aqui e a media robusta, no fim.
  if (fase_tara_ == Tara::Descartando || fase_tara_ == Tara::Coletando)
    alimentar_tara_(bruto);

  return true;
}

// ---------------------------------------------------------------------------
// Tara em segundo plano
// ---------------------------------------------------------------------------

void MedidorForca::pedir_tara(uint8_t amostras)
{
  if (amostras == 0) amostras = 16;
  if (amostras > TARA_AMOSTRAS_MAX) amostras = TARA_AMOSTRAS_MAX;

  tara_pedidas_     = amostras;
  tara_contadas_    = 0;
  tara_descartadas_ = 0;
  tara_usadas_      = 0;
  tara_rejeitadas_  = 0;

  fase_tara_ = Tara::Descartando;
}

uint8_t MedidorForca::tara_progresso(void) const
{
  if (!tarando() || tara_pedidas_ == 0) return 0;

  // Os descartes contam no andamento: para quem olha, a espera comecou no
  // pedido, nao quando a ponte parou de acomodar.
  const uint16_t total = (uint16_t)tara_pedidas_ + TARA_DESCARTES;
  const uint16_t feito = (uint16_t)tara_descartadas_ + tara_contadas_;

  return (uint8_t)((feito * 100U) / total);
}

MedidorForca::Tara MedidorForca::recolher_tara(void)
{
  if (fase_tara_ != Tara::Concluida && fase_tara_ != Tara::Falhou)
    return fase_tara_;

  const Tara desfecho = fase_tara_;
  fase_tara_ = Tara::Ociosa;

  return desfecho;
}

void MedidorForca::alimentar_tara_(int32_t bruto)
{
  if (fase_tara_ == Tara::Descartando)
  {
    if (++tara_descartadas_ < TARA_DESCARTES) return;

    adc_.limpar_filtros();
    fase_tara_ = Tara::Coletando;

    return;
  }

  tara_buffer_[tara_contadas_++] = bruto;

  if (tara_contadas_ >= tara_pedidas_) concluir_tara_();
}

void MedidorForca::concluir_tara_(void)
{
  int32_t media = 0;

  if (!media_robusta_(tara_buffer_, tara_contadas_, media,
                      tara_usadas_, tara_rejeitadas_))
  {
    fase_tara_ = Tara::Falhou;
    return;
  }

  zero_      = media;
  contagens_ = media;

  salvar_();
  recalcular_();

  fase_tara_ = Tara::Concluida;
}

bool MedidorForca::media_robusta_(const int32_t *dados, uint8_t n, int32_t &saida,
                             uint8_t &usadas, uint8_t &rejeitadas)
{
  usadas     = 0;
  rejeitadas = 0;

  if (n == 0) return false;

  // Copia ordenada, para a mediana. Insercao basta: n nunca passa de 64, e um
  // algoritmo melhor custaria mais em codigo do que economizaria em tempo.
  int32_t ordenado[TARA_AMOSTRAS_MAX];

  for (uint8_t i = 0; i < n; i++)
  {
    int32_t v = dados[i];
    uint8_t j = i;

    while (j > 0 && ordenado[j - 1] > v)
    {
      ordenado[j] = ordenado[j - 1];
      j--;
    }

    ordenado[j] = v;
  }

  const int32_t mediana = ordenado[n / 2];

  // Desvio absoluto mediano: a mediana das distancias ate a mediana.
  int32_t desvios[TARA_AMOSTRAS_MAX];

  for (uint8_t i = 0; i < n; i++)
  {
    const int32_t d = dados[i] - mediana;
    int32_t v = (d < 0) ? -d : d;
    uint8_t j = i;

    while (j > 0 && desvios[j - 1] > v)
    {
      desvios[j] = desvios[j - 1];
      j--;
    }

    desvios[j] = v;
  }

  int32_t limite = desvios[n / 2] * TARA_FATOR_MAD;

  if (limite < TARA_DESVIO_MINIMO) limite = TARA_DESVIO_MINIMO;

  int64_t soma = 0;

  for (uint8_t i = 0; i < n; i++)
  {
    const int32_t d = dados[i] - mediana;
    const int32_t v = (d < 0) ? -d : d;

    if (v > limite) { rejeitadas++; continue; }

    soma += dados[i];
    usadas++;
  }

  // Se tudo foi rejeitado, nao ha media que preste e a mediana e o melhor
  // palpite disponivel. Na pratica nao acontece: a propria mediana sempre cai
  // dentro do limite.
  if (usadas == 0)
  {
    saida      = mediana;
    usadas     = 1;
    rejeitadas = (uint8_t)(n - 1);

    return true;
  }

  saida = (int32_t)(soma / usadas);

  return true;
}

bool MedidorForca::media_(uint8_t amostras, int32_t &saida)
{
  if (amostras > TARA_AMOSTRAS_MAX) amostras = TARA_AMOSTRAS_MAX;

  int32_t coletadas[TARA_AMOSTRAS_MAX];
  uint8_t lidas = 0;

  for (uint8_t i = 0; i < amostras; i++)
  {
    // A 10 SPS cada conversao leva 100 ms; 300 ms de prazo cobre uma perda
    // ocasional sem travar a task.
    if (!adc_.aguardar(300)) continue;

    const int32_t bruto = adc_.read_raw();
    const uint32_t u = (uint32_t)bruto & 0xFFFFFF;

    if (u == 0xFFFFFF || u == 0x000000) continue;

    coletadas[lidas++] = bruto;
  }

  if (lidas == 0) return false;

  // Mesma media robusta da tara: um unico ponto absurdo aqui vira escala
  // errada, e escala errada contamina todas as medicoes do ensaio.
  uint8_t usadas = 0, rejeitadas = 0;

  return media_robusta_(coletadas, lidas, saida, usadas, rejeitadas);
}

bool MedidorForca::calibrar(float massa_g)
{
  if (massa_g <= 0.0f) return false;

  adc_.limpar_filtros();

  int32_t media = 0;
  if (!media_(16, media)) return false;

  const int32_t delta = media - zero_;

  if (std::abs(delta) < DELTA_MINIMO) return false;

  escala_ = (float)delta / massa_g;
  valida_ = true;

  contagens_ = media;
  salvar_();
  recalcular_();

  return true;
}

void MedidorForca::limpar(void)
{
  nvs_.abrir(ESPACO, false);
  nvs_.apagar_tudo();
  nvs_.fechar();

  zero_   = 0;
  escala_ = 0.0f;
  valida_ = false;

  recalcular_();
}
