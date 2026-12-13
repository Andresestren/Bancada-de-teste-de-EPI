#pragma once

/**
 * @file memoria_nvs.hpp
 * @brief Ajustes gravados na memoria nao volatil (NVS), sobre a API do ESP-IDF.
 *
 * Cada tipo e gravado sempre no mesmo formato, para que uma versao nova do
 * firmware ache os valores que a anterior deixou, com o mesmo nome e o mesmo
 * tipo. E isso que preserva a calibracao da celula e os ajustes do eixo.
 *
 *   gravar_bool   -> u8 (1 ou 0)      ler_bool  -> u8 == 1
 *   gravar_u8     -> u8
 *   gravar_u16    -> u16
 *   gravar_i32    -> i32
 *   gravar_float  -> blob de 4 bytes
 *
 * Toda gravacao e seguida de commit.
 *
 * A memoria em si (nvs_flash_init) e iniciada uma vez, no app_main. Se ela nao
 * abrir, NADA e apagado: as leituras devolvem o valor padrao e os dados
 * antigos continuam na flash para serem recuperados.
 */

#include <cstddef>
#include <cstdint>

#include "nvs.h"

class MemoriaNvs
{
  public:
    /// Abre um espaco de nomes. Somente leitura falha se o espaco nao existe,
    /// e ai todas as leituras devolvem o padrao.
    bool abrir(const char *espaco, bool somente_leitura);
    void fechar(void);

    /// Apaga todas as chaves do espaco aberto.
    bool apagar_tudo(void);

    bool     ler_bool (const char *chave, bool     padrao);
    uint8_t  ler_u8   (const char *chave, uint8_t  padrao);
    uint16_t ler_u16  (const char *chave, uint16_t padrao);
    int32_t  ler_i32  (const char *chave, int32_t  padrao);
    float    ler_float(const char *chave, float    padrao);

    bool gravar_bool (const char *chave, bool     valor);
    bool gravar_u8   (const char *chave, uint8_t  valor);
    bool gravar_u16  (const char *chave, uint16_t valor);
    bool gravar_i32  (const char *chave, int32_t  valor);
    bool gravar_float(const char *chave, float    valor);

  private:
    bool gravou_(esp_err_t erro);

    nvs_handle_t handle_          = 0;
    bool         aberto_          = false;
    bool         somente_leitura_ = true;
};
