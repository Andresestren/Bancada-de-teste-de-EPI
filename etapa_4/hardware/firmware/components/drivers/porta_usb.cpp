#include "porta_usb.hpp"

#include "driver/usb_serial_jtag.h"
#include "driver/usb_serial_jtag_vfs.h"

#include "tempo.hpp"

namespace
{
  size_t   capacidade_saida = 0;
  bool     instalado        = false;

  std::string pendente;          // linha recebida ainda sem '\n'
  uint32_t    ultimo_byte_ms = 0;

  /// Silencio que encerra uma linha incompleta.
  constexpr uint32_t SILENCIO_MS = 50;

  /// Linha que passa disso nao e comando: e lixo, e sai como esta.
  constexpr size_t   LINHA_MAXIMA = 1024;
}

namespace porta_usb
{

bool iniciar(size_t tam_saida, size_t tam_entrada)
{
  if (instalado) return true;

  usb_serial_jtag_driver_config_t cfg = {};
  cfg.tx_buffer_size = tam_saida;
  cfg.rx_buffer_size = tam_entrada;

  if (usb_serial_jtag_driver_install(&cfg) != ESP_OK) return false;

  // O console do ESP-IDF (mensagens de erro do sistema, e o relatorio de pane
  // se houver uma) tambem sai por esta USB. Depois do driver instalado, ele
  // precisa passar pelo driver, senao os dois disputariam o hardware.
  usb_serial_jtag_vfs_use_driver();

  capacidade_saida = tam_saida;
  instalado        = true;
  return true;
}

size_t buffer_saida(void)
{
  return capacidade_saida;
}

bool escrever(const char *dados, size_t total, uint32_t prazo_ms)
{
  if (!instalado || dados == nullptr || total == 0) return false;

  // Sem computador do outro lado, esperar nao adianta.
  if (!usb_serial_jtag_is_connected()) return false;

  // Caso normal: a linha cabe no buffer e vai de uma vez.
  if (total <= capacidade_saida)
  {
    return usb_serial_jtag_write_bytes(dados, total, pdMS_TO_TICKS(prazo_ms)) == (int)total;
  }

  // Maior que o buffer inteiro (nao acontece com as linhas deste firmware):
  // vai em pedacos de meio buffer, dentro do mesmo prazo.
  const uint32_t limite = agora_ms() + prazo_ms;
  size_t enviados = 0;

  while (enviados < total)
  {
    const int32_t resta = (int32_t)(limite - agora_ms());
    if (resta <= 0) return false;

    size_t pedaco = total - enviados;
    if (pedaco > capacidade_saida / 2) pedaco = capacidade_saida / 2;

    if (usb_serial_jtag_write_bytes(dados + enviados, pedaco, pdMS_TO_TICKS(resta)) != (int)pedaco)
    {
      return false;
    }

    enviados += pedaco;
  }

  return true;
}

bool ler_linha(std::string &linha)
{
  if (!instalado) return false;

  uint8_t buf[64];
  int     lidos;

  while ((lidos = usb_serial_jtag_read_bytes(buf, sizeof(buf), 0)) > 0)
  {
    pendente.append((const char *)buf, (size_t)lidos);
    ultimo_byte_ms = agora_ms();
  }

  const size_t fim = pendente.find('\n');

  if (fim != std::string::npos)
  {
    linha.assign(pendente, 0, fim);
    pendente.erase(0, fim + 1);
    return true;
  }

  if (pendente.empty()) return false;

  if (pendente.size() >= LINHA_MAXIMA || (agora_ms() - ultimo_byte_ms) >= SILENCIO_MS)
  {
    linha.swap(pendente);
    pendente.clear();
    return true;
  }

  return false;
}

}  // namespace porta_usb
