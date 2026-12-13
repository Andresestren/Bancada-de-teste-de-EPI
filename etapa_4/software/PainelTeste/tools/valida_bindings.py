#!/usr/bin/env python3
"""Confere os bindings do XAML contra os ViewModels, e o XML em si.

O Avalonia resolve um binding em tempo de execucao. Um nome errado nao impede a
compilacao: o campo simplesmente aparece vazio na tela, sem erro nenhum, e so
se descobre olhando. Este script faz a conferencia antes.

O programa tem quatro ViewModels e quatro arquivos de tela, e cada tela declara
em x:DataType a qual ViewModel pertence. O script usa essa declaracao para
conferir cada tela contra o ViewModel certo, e segue o DataType dos
DataTemplate para conferir o que esta dentro deles contra a classe do item.

Tambem segue caminhos aninhados. 'Estado.MedidorPosicao.TextoValor' e conferido
trecho por trecho: Estado existe no ViewModel, e o tipo dele e EstadoBancada;
MedidorPosicao existe em EstadoBancada, e o tipo dele e Medidor; TextoValor
existe em Medidor. Era justamente esse tipo de erro que escapava antes, quando
so o primeiro trecho era conferido.

Entende as formas pelas quais um membro chega a uma classe:

  declarado diretamente     public double PassosPorMm => ...
  gerado de um campo        [ObservableProperty] private int _posicao;  -> Posicao
  gerado de um metodo       [RelayCommand] private void Avancar();      -> AvancarCommand
  parametro de record       public record Barra(double AlturaPx);       -> AlturaPx

Uso:  python3 software/tools/valida_bindings.py
"""

import collections
import pathlib
import re
import sys
import xml.etree.ElementTree as ET

RAIZ = pathlib.Path(__file__).resolve().parent.parent

XAML = "{https://github.com/avaloniaui}"
X    = "{http://schemas.microsoft.com/winfx/2006/xaml}"

# Tipos que vem do framework e cujos membros nao estao neste projeto. Um
# caminho que cai num deles para de ser conferido, em vez de acusar erro.
EXTERNOS = {
    "string", "bool", "int", "long", "double", "float", "object",
    "IBrush", "Thickness", "Color", "DateTime", "TimeSpan",
}

# O que toda classe ganha de graca. PropertyChanged vem do ObservableObject do
# CommunityToolkit, e Dispose do IDisposable — nao aparecem no fonte das
# classes e nao podem ser cobrados delas.
HERDADOS = {
    "PropertyChanged", "PropertyChanging", "Dispose",
    "Equals", "GetHashCode", "ToString", "GetType",
}


# ---------------------------------------------------------------- C#

def sem_comentario(texto):
    texto = re.sub(r'///.*', '', texto)
    return re.sub(r'/\*.*?\*/', '', texto, flags=re.S)


def declaracoes(texto):
    """Onde cada classe ou record do arquivo comeca."""
    achados = []

    for m in re.finditer(
        r'\b(?:public|internal)\s+(?:sealed\s+|abstract\s+|partial\s+|static\s+)*'
        r'(class|record|struct)\s+(\w+)',
        texto,
    ):
        achados.append((m.start(), m.group(2), m.end()))

    return achados


def membros_por_classe(arquivos):
    """Mapeia classe -> membros, e (classe, membro) -> tipo declarado."""
    membros = collections.defaultdict(set)
    metodos = collections.defaultdict(set)
    tipos   = {}
    repetidos = []

    for caminho in arquivos:
        texto = sem_comentario(caminho.read_text(encoding="utf-8"))
        marcos = declaracoes(texto)

        if not marcos:
            continue

        for i, (inicio, classe, fim_decl) in enumerate(marcos):
            fim   = marcos[i + 1][0] if i + 1 < len(marcos) else len(texto)
            corpo = texto[fim_decl:fim]

            vistos = []

            # Parametros posicionais de record viram propriedades publicas
            cabeca = texto[fim_decl:fim_decl + 400]
            par = re.match(r'\s*\(([^)]*)\)', cabeca)
            if par:
                for p in par.group(1).split(','):
                    p = p.strip()
                    if not p:
                        continue
                    partes = p.split()
                    if len(partes) >= 2:
                        vistos.append((partes[-1], partes[-2]))

            # Propriedades escritas a mao, com corpo ou com get/set
            for m in re.finditer(
                r'public\s+(?:static\s+)?(?:readonly\s+)?([\w<>\[\]?.]+)\s+(\w+)\s*(?:=>|\{)',
                corpo,
            ):
                vistos.append((m.group(2), m.group(1)))

            # [ObservableProperty] private tipo _nome;  ->  Nome
            for m in re.finditer(
                r'\[ObservableProperty\](?:\s*\[[^\]]*\])*\s*private\s+([\w<>\[\]?.]+)\s+_(\w+)',
                corpo,
            ):
                nome = m.group(2)
                vistos.append((nome[0].upper() + nome[1:], m.group(1)))

            # [RelayCommand] private void Nome(...)  ->  NomeCommand
            for m in re.finditer(
                r'\[RelayCommand(?:\([^)]*\))?\](?:\s*\[[^\]]*\])*\s*'
                r'private\s+(?:async\s+)?[\w<>\[\]?.]+\s+(\w+)\s*\(',
                corpo,
            ):
                vistos.append((m.group(1) + "Command", "ICommand"))

            # Metodos publicos, que o XAML nao usa mas uma classe chama na
            # outra. Ficam a parte para nao contarem como membro repetido
            # quando ha sobrecarga.
            for m in re.finditer(
                r'public\s+(?:static\s+)?(?:async\s+)?[\w<>\[\]?.]+\s+(\w+)\s*\(',
                corpo,
            ):
                metodos[classe].add(m.group(1))

            # Metodo que devolve tupla nomeada: o tipo de retorno tem
            # parenteses e nao casa com o padrao acima
            for m in re.finditer(
                r'public\s+(?:static\s+)?(?:async\s+)?\([^)]*\)\s+(\w+)\s*\(',
                corpo,
            ):
                metodos[classe].add(m.group(1))

            # Eventos, que uma classe assina na outra
            for m in re.finditer(
                r'public\s+event\s+[\w<>\[\]?.,\s]+?\s+(\w+)\s*[;=]',
                corpo,
            ):
                metodos[classe].add(m.group(1))

            contagem = collections.Counter(n for n, _ in vistos)
            for nome, n in contagem.items():
                if n > 1:
                    repetidos.append(f"{classe}.{nome} declarado {n} vezes")

            for nome, tipo in vistos:
                membros[classe].add(nome)
                tipos[(classe, nome)] = tipo.rstrip('?').split('<')[0]

    return membros, metodos, tipos, repetidos


def chamadas_entre_classes(arquivos, membros, metodos, tipos):
    """Confere o que uma classe chama na outra.

    A casca chama metodos nas tres telas, as telas leem o estado da bancada, e
    nada disso aparece no XAML — logo nada disso era conferido. E e o mesmo tipo
    de erro que ja chegou ao usuario uma vez no firmware: metodo declarado com
    um nome e chamado com outro, que so o compilador pegava.
    """
    erros = []

    for caminho in arquivos:
        texto = sem_comentario(caminho.read_text(encoding="utf-8"))
        marcos = declaracoes(texto)

        for i, (_, classe, fim_decl) in enumerate(marcos):
            fim   = marcos[i + 1][0] if i + 1 < len(marcos) else len(texto)
            corpo = texto[fim_decl:fim]

            # Campos e propriedades desta classe cujo tipo e uma classe daqui
            locais = {}

            for m in re.finditer(
                r'private\s+(?:readonly\s+)?([A-Z][\w<>\[\]?.]*)\s+(_\w+)\s*[;=]', corpo
            ):
                locais[m.group(2)] = m.group(1).rstrip('?').split('<')[0]

            for nome in membros.get(classe, ()):
                tipo = tipos.get((classe, nome))
                if tipo:
                    locais[nome] = tipo

            for alvo, membro in re.findall(r'\b(_?\w+)\.(\w+)\b', corpo):
                tipo = locais.get(alvo)

                if not tipo or tipo in EXTERNOS or tipo not in membros:
                    continue

                if (membro in membros[tipo]
                        or membro in metodos.get(tipo, ())
                        or membro in HERDADOS):
                    continue

                erros.append(f"{caminho.name}: {classe} usa {alvo}.{membro}, "
                             f"que {tipo} nao expoe")

    return erros


def coerencia(arquivos, membros):
    """Erros de C# que o compilador pega, mas so depois de um minuto compilando."""
    erros = []

    link = RAIZ / "Protocol/LinkSerial.cs"
    declarados_link = set()
    if link.is_file():
        declarados_link = set(re.findall(
            r'public\s+(?:static\s+)?[\w<>\[\]?]+\s+(\w+)\s*\(',
            link.read_text(encoding="utf-8")))

    msg = RAIZ / "Protocol/Mensagens.cs"
    campos_msg = set()
    if msg.is_file():
        campos_msg = set(re.findall(
            r'public\s+[\w<>\[\]?]+\s+(\w+)\s*\{\s*get',
            msg.read_text(encoding="utf-8")))

    for caminho in arquivos:
        texto = sem_comentario(caminho.read_text(encoding="utf-8"))
        nome_arq = caminho.name

        # Um nome de classe deste arquivo, para resolver os nameof
        locais = {c for _, c, _ in declaracoes(texto)}
        expostos = set()
        for c in locais:
            expostos |= membros.get(c, set())

        alvos = set(re.findall(r'NotifyPropertyChangedFor\(nameof\((\w+)\)\)', texto))
        for nome in sorted(alvos - expostos):
            erros.append(f"{nome_arq}: NotifyPropertyChangedFor aponta para "
                         f"{nome}, que nao existe na classe")

        if declarados_link:
            for nome in sorted(set(re.findall(r'_link\.(\w+)\s*\(', texto)) - declarados_link):
                erros.append(f"{nome_arq}: _link.{nome}() nao existe em LinkSerial")

        if campos_msg:
            usados = set(re.findall(r'\bt\.(\w+)', texto))
            for nome in sorted(usados - campos_msg):
                erros.append(f"{nome_arq}: campo {nome} lido da telemetria nao "
                             f"existe em Mensagens")

        campos = re.findall(r'private\s+(?:readonly\s+)?[\w<>\[\]?.]+\s+(_\w+)\s*[;=]', texto)
        for nome, n in collections.Counter(campos).items():
            if n > 1:
                erros.append(f"{nome_arq}: campo {nome} declarado {n} vezes")

    return erros


# Metodos por onde a telemetria entra no estado. Desde que ela passou a vir em
# duas cadencias, sao dois — e este nome estar errado desliga a regra dos dois
# donos em silencio, que e exatamente o que aconteceu quando a divisao foi
# feita e este arquivo nao acompanhou.
PORTAS_DA_TELEMETRIA = ("AoReceberRapida", "AoReceberLenta")


def corpo_do_metodo(texto, nome):
    """O corpo de um metodo, achando a chave que o fecha."""
    m = re.search(r'\b' + nome + r'\s*\([^)]*\)[^{;]*\{', texto)

    if not m:
        return None

    i, nivel = m.end(), 1
    while i < len(texto) and nivel > 0:
        if texto[i] == '{':
            nivel += 1
        elif texto[i] == '}':
            nivel -= 1
        i += 1

    return texto[m.end():i]


def escritas_pela_telemetria(arquivos):
    """Propriedades que a chegada de telemetria sobrescreve."""
    escritas = set()

    for caminho in arquivos:
        texto = sem_comentario(caminho.read_text(encoding="utf-8"))

        for porta in PORTAS_DA_TELEMETRIA:
            corpo = corpo_do_metodo(texto, porta)

            if corpo is None:
                continue

            escritas |= set(re.findall(r'(?:^|[{;]|\s)([A-Z]\w*)\s*=(?!=)', corpo))

    if not escritas:
        raise SystemExit(
            "valida_bindings: nenhuma porta de telemetria encontrada. "
            f"PORTAS_DA_TELEMETRIA={PORTAS_DA_TELEMETRIA} ainda existe? "
            "Sem isso a regra dos dois donos nao confere nada.")

    return escritas


def destinos_existem(arquivos, membros):
    """
    Toda propriedade que a telemetria escreve tem que existir.

    O compilador pegaria isto, mas o compilador esta na maquina dele e este
    script esta aqui. Dois nomes inventados numa reescritura ja chegaram na
    bancada como erro de build; esta funcao e para isso nao se repetir.
    """
    erros = []

    for caminho in arquivos:
        texto = sem_comentario(caminho.read_text(encoding="utf-8"))

        # A classe que recebe: a que declara as portas.
        m = re.search(r'class\s+(\w+)', texto)
        if not m:
            continue

        classe = m.group(1)

        for porta in PORTAS_DA_TELEMETRIA:
            corpo = corpo_do_metodo(texto, porta)

            if corpo is None:
                continue

            for nome in re.findall(r'(?:^|[{;]|\s)([A-Z]\w*)\s*=(?!=)', corpo):
                if nome in membros.get(classe, set()):
                    continue

                erros.append(
                    f"{caminho.name}: {porta} escreve em {nome}, "
                    f"que {classe} nao tem")

    return erros


# ---------------------------------------------------------------- XAML

# Atributo pelo qual cada controle recebe entrada do operador. Uma propriedade
# ligada a um destes e escrita pela telemetria pertence a dois donos ao mesmo
# tempo, e perde sempre para o ultimo pacote que chegar.
CONTROLES_DE_ENTRADA = {
    "Slider":          ("Value",),
    "CheckBox":        ("IsChecked",),
    "ToggleSwitch":    ("IsChecked",),
    "RadioButton":     ("IsChecked",),
    "TextBox":         ("Text",),
    "NumericUpDown":   ("Value",),
    "ComboBox":        ("SelectedItem", "SelectedIndex"),
    "AutoCompleteBox": ("Text", "SelectedItem"),
    "DatePicker":      ("SelectedDate",),
    "TimePicker":      ("SelectedTime",),
}


def tipo_declarado(elemento):
    """O DataType de um DataTemplate, sem o prefixo de namespace."""
    for chave in ("DataType", X + "DataType"):
        valor = elemento.get(chave)
        if valor:
            return valor.split(':')[-1].strip()

    return None


def caminho_do_binding(expressao):
    """O caminho de um {Binding ...}, ou None quando nao ha caminho."""
    corpo = expressao.strip()
    primeiro = corpo.split(',')[0].strip()

    if primeiro.startswith("Path="):
        primeiro = primeiro[5:].strip()

    # '!' nega um booleano; '#' e '$' saem do contexto de dados
    primeiro = primeiro.lstrip('!')

    if not primeiro or primeiro.startswith(('$', '#')):
        return None

    return primeiro


def percorrer(elemento, tipo_atual, achados):
    """Desce a arvore anotando em cada elemento o tipo de dados que vale nele.

    O tipo de dados muda ao entrar num DataTemplate, e e isso que permite
    conferir o que esta dentro de um molde de item contra a classe do item, e
    nao contra o ViewModel da tela.
    """
    tag = elemento.tag.replace(XAML, '').replace(X, '')

    if tag.endswith("DataTemplate"):
        tipo_atual = tipo_declarado(elemento) or tipo_atual
    else:
        declarado = elemento.get(X + "DataType")
        if declarado:
            tipo_atual = declarado.split(':')[-1].strip()

    ligacoes = {}

    for attr, valor in elemento.attrib.items():
        m = re.fullmatch(r'\{Binding\s*([^}]*)\}', valor.strip())
        if not m:
            continue

        ligacoes[attr.replace(XAML, '').replace(X, '')] = m.group(1)

    achados.append((tag, ligacoes, tipo_atual))

    for filho in elemento:
        percorrer(filho, tipo_atual, achados)


def conferir_caminho(tipo, caminho, membros, tipos):
    """Devolve a falha, ou None se o caminho existe inteiro."""
    if tipo is None or tipo not in membros:
        return None

    atual = tipo

    for trecho in caminho.split('.'):
        trecho = trecho.split('[')[0].strip()

        if not re.fullmatch(r'\w+', trecho):
            return None

        if atual in EXTERNOS or atual not in membros:
            return None

        if trecho not in membros[atual]:
            return f"{atual} nao expoe {trecho}"

        atual = tipos.get((atual, trecho), "")

    return None


def dois_donos(tag, ligacoes, tipo, membros, tipos, escritas):
    """Procura o defeito que ja escapou tres vezes neste projeto.

    Uma propriedade ligada a um controle de entrada e tambem escrita quando
    chega telemetria tem dois donos. O operador arrasta o controle, o proximo
    pacote devolve o valor da placa por cima, e o controle volta sozinho — ou,
    numa caixa de marcar, pisca entre os dois estados.

    Agora que o estado da placa vive inteiro em EstadoBancada, a regra fica
    mais simples e mais larga: controle de entrada ligado a qualquer caminho
    que atravesse EstadoBancada e erro, porque aquela classe toda pertence a
    telemetria.
    """
    erros = []

    for attr in CONTROLES_DE_ENTRADA.get(tag, ()):
        if attr not in ligacoes:
            continue

        caminho = caminho_do_binding(ligacoes[attr])
        if not caminho:
            continue

        raiz = caminho.split('.')[0].split('[')[0]

        if raiz in escritas:
            erros.append(f"{tag}.{attr} esta ligado a {raiz}, que a telemetria "
                         f"tambem escreve — o controle sera sobrescrito a cada pacote")

        if tipo and tipos.get((tipo, raiz)) == "EstadoBancada":
            erros.append(f"{tag}.{attr} esta ligado a {caminho}, que e estado "
                         f"da placa — entrada do operador nao vive em EstadoBancada")

    # Uma caixa de marcar com IsChecked e Command ao mesmo tempo: o Avalonia
    # atualiza IsChecked antes de disparar o Command, entao o comando le o valor
    # que o proprio clique acabou de mudar.
    if tag in ("CheckBox", "ToggleSwitch", "RadioButton"):
        if "IsChecked" in ligacoes and "Command" in ligacoes:
            erros.append(f"{tag} tem IsChecked e Command ao mesmo tempo; o comando "
                         f"le o estado ja alterado pelo proprio clique")

    return erros


def assinaturas_do_link():
    """Mapeia metodo do LinkSerial -> (minimo de argumentos, maximo)."""
    caminho = RAIZ / "Protocol/LinkSerial.cs"

    if not caminho.is_file():
        return {}

    texto = sem_comentario(caminho.read_text(encoding="utf-8"))
    assinaturas = {}

    for m in re.finditer(
        r"public\s+(?:static\s+)?(?:async\s+)?[\w<>\[\]?]+\s+(\w+)\s*\(([^)]*)\)",
        texto,
    ):
        nome, params = m.group(1), m.group(2).strip()

        if not params:
            assinaturas[nome] = (0, 0)
            continue

        partes = [p.strip() for p in params.split(",") if p.strip()]
        opcionais = sum(1 for p in partes if "=" in p)

        assinaturas[nome] = (len(partes) - opcionais, len(partes))

    return assinaturas


def conta_argumentos(texto, inicio):
    """Conta argumentos de uma chamada, respeitando parenteses aninhados."""
    nivel, args, viu_algo = 0, 0, False

    for i in range(inicio, len(texto)):
        c = texto[i]

        if c in "([{":
            nivel += 1
            if nivel == 1:
                continue

        elif c in ")]}":
            nivel -= 1
            if nivel == 0:
                return args + (1 if viu_algo else 0)

        elif c == "," and nivel == 1:
            args += 1
            continue

        if nivel >= 1 and not c.isspace():
            viu_algo = True

    return -1


def chamadas_do_link(arquivos):
    """Confere nome E numero de argumentos de cada chamada ao LinkSerial.

    O nome sozinho nao basta. Tirar um parametro da chamada e esquecer a
    assinatura compila do lado do firmware e quebra do lado do PC, e so o
    compilador do C# acusa — depois de restaurar os pacotes.
    """
    assinaturas = assinaturas_do_link()
    erros = []

    if not assinaturas:
        return erros

    for caminho in arquivos:
        if caminho.name == "LinkSerial.cs":
            continue

        texto = sem_comentario(caminho.read_text(encoding="utf-8"))

        for m in re.finditer(r"_link\.(\w+)\s*\(", texto):
            nome = m.group(1)

            if nome not in assinaturas:
                erros.append(f"{caminho.name}: _link.{nome}() nao existe em LinkSerial")
                continue

            minimo, maximo = assinaturas[nome]
            dados = conta_argumentos(texto, m.end() - 1)

            if dados < 0:
                continue

            if dados < minimo or dados > maximo:
                faixa = f"{minimo}" if minimo == maximo else f"{minimo} a {maximo}"
                erros.append(
                    f"{caminho.name}: _link.{nome}() recebe {dados} argumento(s), "
                    f"mas a assinatura pede {faixa}"
                )

    return erros


# ---------------------------------------------------------------- principal

def main():
    fontes = sorted(
        p for p in RAIZ.rglob("*.cs")
        if "bin" not in p.parts and "obj" not in p.parts
    )

    if not fontes:
        print(f"nenhum fonte C# encontrado em {RAIZ}")
        return 1

    membros, metodos, tipos, repetidos = membros_por_classe(fontes)
    escritas = escritas_pela_telemetria(fontes)

    erros = list(repetidos) + coerencia(fontes, membros)
    erros += chamadas_entre_classes(fontes, membros, metodos, tipos)
    erros += chamadas_do_link(fontes)
    erros += destinos_existem(fontes, membros)
    total = 0

    for xaml in sorted(RAIZ.rglob("*.axaml")):
        if "bin" in xaml.parts or "obj" in xaml.parts:
            continue

        try:
            raiz = ET.parse(xaml).getroot()
        except ET.ParseError as e:
            erros.append(f"{xaml.name}: XML malformado — {e}")
            continue

        tag_raiz = raiz.tag.replace(XAML, '')
        tipo_raiz = (raiz.get(X + "DataType") or "").split(':')[-1].strip() or None

        # App.axaml e os arquivos de estilo nao tem contexto de dados
        if tag_raiz not in ("Window", "UserControl"):
            continue

        if tipo_raiz is None:
            erros.append(f"{xaml.name}: a raiz nao declara x:DataType, "
                         f"e sem isso os bindings dela nao sao conferidos")

        achados = []
        percorrer(raiz, tipo_raiz, achados)

        for tag, ligacoes, tipo in achados:
            for attr, expressao in ligacoes.items():
                caminho = caminho_do_binding(expressao)
                if not caminho:
                    continue

                total += 1
                falha = conferir_caminho(tipo, caminho, membros, tipos)

                if falha:
                    erros.append(f"{xaml.name}: {tag}.{attr} liga a {caminho} — {falha}")

            for problema in dois_donos(tag, ligacoes, tipo, membros, tipos, escritas):
                erros.append(f"{xaml.name}: {problema}")

    classes = len([c for c in membros if membros[c]])
    print(f"{classes} classes expoem {sum(len(v) for v in membros.values())} membros "
          f"| XAML usa {total} caminhos")

    if erros:
        print(f"\n{len(erros)} problema(s):")
        for e in erros:
            print(f"  - {e}")
        return 1

    print("\nsem problemas")
    return 0


if __name__ == "__main__":
    sys.exit(main())
