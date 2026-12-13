#include "memoria_nvs.hpp"

bool MemoriaNvs::abrir(const char *espaco, bool somente_leitura)
{
  if (aberto_) return false;

  somente_leitura_ = somente_leitura;

  if (nvs_open(espaco, somente_leitura ? NVS_READONLY : NVS_READWRITE, &handle_) != ESP_OK)
  {
    return false;
  }

  aberto_ = true;
  return true;
}

void MemoriaNvs::fechar(void)
{
  if (!aberto_) return;

  nvs_close(handle_);
  aberto_ = false;
}

bool MemoriaNvs::apagar_tudo(void)
{
  if (!aberto_ || somente_leitura_) return false;

  if (nvs_erase_all(handle_) != ESP_OK) return false;

  return nvs_commit(handle_) == ESP_OK;
}

// ---------------------------------------------------------------------------
// Leitura: chave ausente ou de outro tipo devolve o padrao
// ---------------------------------------------------------------------------

bool MemoriaNvs::ler_bool(const char *chave, bool padrao)
{
  return ler_u8(chave, padrao ? 1 : 0) == 1;
}

uint8_t MemoriaNvs::ler_u8(const char *chave, uint8_t padrao)
{
  uint8_t valor = padrao;
  if (aberto_ && nvs_get_u8(handle_, chave, &valor) != ESP_OK) valor = padrao;
  return valor;
}

uint16_t MemoriaNvs::ler_u16(const char *chave, uint16_t padrao)
{
  uint16_t valor = padrao;
  if (aberto_ && nvs_get_u16(handle_, chave, &valor) != ESP_OK) valor = padrao;
  return valor;
}

int32_t MemoriaNvs::ler_i32(const char *chave, int32_t padrao)
{
  int32_t valor = padrao;
  if (aberto_ && nvs_get_i32(handle_, chave, &valor) != ESP_OK) valor = padrao;
  return valor;
}

float MemoriaNvs::ler_float(const char *chave, float padrao)
{
  if (!aberto_) return padrao;

  size_t tamanho = 0;
  if (nvs_get_blob(handle_, chave, nullptr, &tamanho) != ESP_OK) return padrao;
  if (tamanho != sizeof(float)) return padrao;

  float valor = padrao;
  if (nvs_get_blob(handle_, chave, &valor, &tamanho) != ESP_OK) return padrao;

  return valor;
}

// ---------------------------------------------------------------------------
// Gravacao: cada valor vai com commit
// ---------------------------------------------------------------------------

bool MemoriaNvs::gravou_(esp_err_t erro)
{
  if (erro != ESP_OK) return false;
  return nvs_commit(handle_) == ESP_OK;
}

bool MemoriaNvs::gravar_bool(const char *chave, bool valor)
{
  return gravar_u8(chave, valor ? 1 : 0);
}

bool MemoriaNvs::gravar_u8(const char *chave, uint8_t valor)
{
  if (!aberto_ || somente_leitura_) return false;
  return gravou_(nvs_set_u8(handle_, chave, valor));
}

bool MemoriaNvs::gravar_u16(const char *chave, uint16_t valor)
{
  if (!aberto_ || somente_leitura_) return false;
  return gravou_(nvs_set_u16(handle_, chave, valor));
}

bool MemoriaNvs::gravar_i32(const char *chave, int32_t valor)
{
  if (!aberto_ || somente_leitura_) return false;
  return gravou_(nvs_set_i32(handle_, chave, valor));
}

bool MemoriaNvs::gravar_float(const char *chave, float valor)
{
  if (!aberto_ || somente_leitura_) return false;
  return gravou_(nvs_set_blob(handle_, chave, &valor, sizeof(valor)));
}
