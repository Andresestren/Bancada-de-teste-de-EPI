#include "ads1232.hpp"

#include <cstdlib>

#include "io.hpp"
#include "tempo.hpp"

ADS1232::ADS1232(uint8_t pin_dout, uint8_t pin_sclk, uint8_t pin_pwdn)
  : pin_dout(pin_dout), pin_sclk(pin_sclk), pin_pwdn(pin_pwdn),
    ultimo_bruto(0), ultimo_filtrado(0), contador(0),
    idx_mediana(0), idx_media(0), preenchidas(0)
{
  for (uint8_t i = 0; i < TAM_MEDIANA; i++) buf_mediana[i] = 0;
  for (uint8_t i = 0; i < TAM_MEDIA;   i++) buf_media[i]   = 0;
}

void ADS1232::begin(void)
{
  io_config_entrada(pin_dout);
  io_config_saida(pin_sclk);
  io_config_saida(pin_pwdn);

  io_escrever(pin_sclk, false);
  power_up();
}

void ADS1232::power_up(void)
{
  io_escrever(pin_pwdn, false);
  espera_us(50);
  io_escrever(pin_pwdn, true);
  espera_ms(50);              // aguarda a referencia interna estabilizar
}

bool ADS1232::is_ready(void)
{
  return (!io_ler(pin_dout));
}

bool ADS1232::aguardar(uint32_t timeout_ms)
{
  uint32_t inicio = agora_ms();

  while (!is_ready())
  {
    if (agora_ms() - inicio > timeout_ms) return false;
    vTaskDelay(pdMS_TO_TICKS(1));
  }

  return true;
}

int32_t ADS1232::read_raw(void)
{
  uint32_t valor = 0;

  // Secao critica: o ADS1232 desliga se SCLK ficar alto por tempo demais, e o
  // escalonador nao pode interromper a sequencia no meio dos 24 bits.
  portENTER_CRITICAL(&mux);

  for (uint8_t i = 0; i < 24; i++)
  {
    io_escrever(pin_sclk, true);
    espera_us(2);
    io_escrever(pin_sclk, false);
    espera_us(2);

    // O ADS1232 atualiza DOUT na borda de descida de SCLK, entao o bit so e
    // valido depois que o clock desce. Ler com SCLK ainda em nivel alto captura
    // o bit anterior e desloca a palavra inteira em uma posicao.
    valor = (valor << 1) | (uint32_t)io_ler(pin_dout);
  }

  // Nao ha pulso adicional de SCLK. O ADS1232 libera a linha apos o 24o pulso,
  // e verificar o nivel de DOUT neste ponto leria o ultimo bit ainda presente na
  // linha, nao o estado dela: a verificacao acompanharia a paridade da amostra e
  // dispararia pulsos de forma arbitraria.

  // O vigesimo quinto pulso. Pelo datasheet, e ele que leva o DRDY/DOUT de
  // volta ao nivel alto, encerrando a leitura e liberando a linha.
  //
  // Sem ele o chip mantem o DOUT em nivel baixo. A rotina de leitura, achando
  // a linha ainda baixa, dispara uma segunda leitura — e o primeiro pulso dela
  // chega como vigesimo sexto, cuja borda de descida inicia a calibracao de
  // offset. Durante a calibracao as entradas analogicas sao desligadas por
  // dentro do chip, e o resultado sao oito ciclos de conversao sem dado util,
  // oitocentos milissegundos de cegueira a cada ocorrencia.
  //
  // Vale registrar o que NAO e verdade, porque ja foi anotado errado aqui: nao
  // existe troca de canal por contagem de pulsos neste chip. O multiplexador
  // obedece aos pinos A0 e TEMP, ambos amarrados em terra nesta placa.
  //
  // Emitido dentro da mesma secao critica para que o escalonador nao o separe
  // dos 24 de dados.
  io_escrever(pin_sclk, true);
  espera_us(2);
  io_escrever(pin_sclk, false);
  espera_us(2);

  portEXIT_CRITICAL(&mux);

  // Extensao de sinal de 24 para 32 bits (complemento de dois)
  if (valor & 0x800000) valor |= 0xFF000000;

  ultimo_bruto = (int32_t)valor;
  contador++;

  return ultimo_bruto;
}

int32_t ADS1232::filtrar(int32_t amostra)
{
  // Estagio 1: mediana de 5, para descartar picos isolados
  buf_mediana[idx_mediana] = amostra;
  idx_mediana = (idx_mediana + 1) % TAM_MEDIANA;

  int32_t ordenado[TAM_MEDIANA];
  for (uint8_t i = 0; i < TAM_MEDIANA; i++) ordenado[i] = buf_mediana[i];

  for (uint8_t i = 1; i < TAM_MEDIANA; i++)
  {
    int32_t chave = ordenado[i];
    int8_t  j     = i - 1;

    while (j >= 0 && ordenado[j] > chave)
    {
      ordenado[j + 1] = ordenado[j];
      j--;
    }
    ordenado[j + 1] = chave;
  }

  int32_t mediana = ordenado[TAM_MEDIANA / 2];

  // Estagio 2: media movel, para reduzir o ruido aleatorio restante
  buf_media[idx_media] = mediana;
  idx_media = (idx_media + 1) % TAM_MEDIA;

  if (preenchidas < TAM_MEDIA) preenchidas++;

  int64_t soma = 0;
  for (uint8_t i = 0; i < preenchidas; i++) soma += buf_media[i];

  ultimo_filtrado = (int32_t)(soma / preenchidas);

  return ultimo_filtrado;
}

int32_t ADS1232::filtrar_valor(int32_t amostra)
{
  return filtrar(amostra);
}

void ADS1232::limpar_filtros(void)
{
  idx_mediana = 0;
  idx_media   = 0;
  preenchidas = 0;
}

bool ADS1232::is_saturated(void) const
{
  // Acima de 95% da escala de 24 bits com sinal
  return (std::abs(ultimo_bruto) > 7969177L);
}
