# Spoofer de serial de disco — driver WDM x64

> Estudo sobre como o Windows expõe o serial dos discos e como um driver de kernel pode
> reescrevê-lo em tempo real, sem tocar no hardware, sem gravar nada em disco ou registro e
> sem afetar nenhuma outra propriedade do dispositivo.

Este repositório é a reimplementação completa do estudo original: o driver compila, carrega,
intercepta três caminhos de leitura e restaura a tabela de dispatch no unload. Vem com build
automatizado, testes unitários e uma ferramenta que compara o serial reportado por cada
caminho.

## O que mudou em relação ao estudo original

O código original era explicitamente incompleto — o hook e a montagem das completion routines
tinham sido removidos, `fnv.hpp` não existia (o projeto não compilava) e não havia build,
testes nem verificação. Nesta versão:

| Área | Antes | Agora |
|---|---|---|
| Hook | removido, só comentários | `hooked_device_control` + `apply_hook` completos, com `ObReferenceObjectByName` e troca atômica da dispatch table |
| Rotinas de conclusão | esqueleto | registro manual do `IO_COMPLETION_ROUTINE` com contexto, encadeamento e liberação de pool |
| Unload | inexistente | restaura a dispatch table e solta a referência do `DRIVER_OBJECT` |
| `fnv.hpp` | ausente | `fnv1a.hpp`, com a base canônica do FNV-1a 64 (o original usava `1469598103934665603`, com um dígito faltando) |
| Gerador | usava `<random>`/`<tuple>` no kernel | `xorshift64` sem STL, com preservação de formato e de caixa |
| Overflow | `memcpy` do serial para `char[21]` sem clamp | comprimento limitado ao buffer real do IRP |
| Serial hexadecimal | podia virar `G`–`Z` | continua hexadecimal |
| Rotina SMART | só 20 bytes crus | valida `cBufferSize`, `bDriverError` e limites |
| Rotas cobertas | 2 | 3 (inclui `IOCTL_ATA_PASS_THROUGH`) |
| Retorno da completion | `STATUS_SUCCESS` fixo | devolve o status real do IRP |
| Build | nenhum | `build.ps1` com dois caminhos (MSBuild/WDK e WDK via NuGet) + `.vcxproj` |
| Testes | nenhum | 116 mil verificações em user mode |
| Interface | nenhuma | `Ui\SpooferGui.exe`: estado do serviço, serial por caminho e controles de instalar/parar/remover |
| Verificação | `Get-CimInstance` | `Tools\DeviceIdProbe.ps1` compara WMI, storage property, SMART e ATA pass-through |

## Como o Windows entrega o serial

Toda operação de I/O no Windows é um **IRP** (*I/O Request Packet*). Para ler o serial, um
programa abre `\\.\PhysicalDriveN` e envia `DeviceIoControl` com
`IOCTL_STORAGE_QUERY_PROPERTY`. O IRP desce a pilha de storage até o driver de classe
`\Driver\Disk` (disk.sys), que responde com um `STORAGE_DEVICE_DESCRIPTOR`; o campo
`SerialNumberOffset` aponta para a string do serial dentro do mesmo buffer.

É esse o caminho usado pelo WMI (`Win32_DiskDrive`), pelo CIM, pelo PowerShell e pela maioria
dos anticheats. Existem outros dois caminhos legados para o mesmo dado:

* `SMART_RCV_DRIVE_DATA` — devolve o bloco `IDENTIFY DEVICE` do padrão ATA (512 bytes), com o
  serial nos words 10–19 (bytes 20–39);
* `IOCTL_ATA_PASS_THROUGH` com o comando `IDENTIFY DEVICE` (0xEC), que devolve o mesmo bloco.

## Como o driver funciona

A técnica é um *man-in-the-middle* transparente na pilha de kernel:

1. **Hook da dispatch table.** Em `DriverEntry`, o driver obtém o `DRIVER_OBJECT` de
   `\Driver\Disk` com `ObReferenceObjectByName` e troca
   `MajorFunction[IRP_MJ_DEVICE_CONTROL]` pelo próprio handler com
   `InterlockedExchangePointer`, guardando o original.
2. **Filtro seletivo.** O handler olha o `IoControlCode`. Só para os três IOCTLs acima ele
   instala uma completion routine no *current stack location* — depois de salvar a rotina e o
   contexto que já estavam lá — e repassa o IRP para o handler original.
3. **Reescrita na volta.** Quando o disco responde, o IRP sobe a pilha e a completion routine
   roda com o buffer já preenchido: valida os offsets, localiza o serial e reescreve os bytes
   *in place*, antes de entregar a resposta ao processo que perguntou.

```text
[WMI / anticheat / PowerShell]
      │  DeviceIoControl(IOCTL_STORAGE_QUERY_PROPERTY)
      ▼
[spoofer.sys]  ── registra completion routine ──►  [\Driver\Disk original]
      ▲                                              │ IRP desce...
      │  completion: reescreve o serial               ▼
[WMI / anticheat] ◄── resposta com serial falso ── [disco físico (intocado)]
```

Decisões que mantêm o comportamento discreto:

* **Nada falha.** Nenhum IOCTL é bloqueado, atrasado ou escondido; o dispositivo real continua
  sendo consultado e o chamador recebe uma resposta bem formada.
* **Nada é inventado.** O serial falso tem o mesmo comprimento e o mesmo formato do original.
* **Encadeamento.** Se já existia uma completion routine no stack location, ela é chamada com
  o contexto original.
* **Zero persistência.** Nada é gravado em disco ou no registro; o serial volta ao original no
  reboot e a dispatch table é restaurada no unload.

## Cobertura real

| Caminho | Coberto | Observação |
|---|---|---|
| `IOCTL_STORAGE_QUERY_PROPERTY` / `StorageDeviceProperty` | sim | WMI, CIM, `DeviceIoControl` direto |
| `SMART_RCV_DRIVE_DATA` | sim | bloco ATA `IDENTIFY DEVICE` |
| `IOCTL_ATA_PASS_THROUGH` (buffered) + `IDENTIFY DEVICE` | sim | |
| `IOCTL_ATA_PASS_THROUGH_DIRECT`, `IOCTL_SCSI_PASS_THROUGH(_DIRECT)` | não | o buffer de dados vive na memória do processo chamador; reescrevê-lo na completion exigiria anexar ao processo em IRQL arbitrário |
| `IOCTL_STORAGE_PROTOCOL_COMMAND` (identify NVMe) | não | mesma classe de problema (buffer de protocolo apontado por ponteiro) |
| VPD page 0x80 via SCSI | não | idem |
| Serial de volume, GPU, SMBIOS, TPM, MAC | não | subsistemas diferentes, cada um com técnica própria |

Ou seja: o driver cobre o caminho que o WMI e a maioria dos anticheats usa, mas **não é uma
cobertura total**. Se o alvo lê o serial por SCSI/NVMe pass-through, ele continua vendo o valor
real. E como o hook mexe na dispatch table de outro driver, a técnica é detectável por quem
inspeciona estruturas de kernel — ela reduz a superfície de identificação, não a elimina.

## Geração do serial falso

`serial_gen.cpp` é compilado tanto no driver quanto no binário de teste, e não depende de STL:

1. o serial original é hasheado com **FNV-1a 64**;
2. o hash é XOR-ado com o timestamp do boot (`KeQuerySystemTimePrecise`), então cada disco
   recebe um valor diferente, estável durante a sessão e diferente a cada reboot;
3. um **xorshift64** gera os bytes de reposição;
4. cada caractere alfanumérico é substituído por outro da mesma classe — dígito continua
   dígito, maiúscula continua maiúscula, minúscula continua minúscula; se o serial inteiro for
   hexadecimal, as letras ficam restritas a `A`–`F`;
5. espaços, hífens, pontos e o padding do campo fixo de 20 bytes do ATA são preservados.

## Estrutura

```text
Source/
  hwid.cpp          driver: hook, validação de buffer, completion routines, unload
  serial_gen.cpp    gerador de serial (kernel + user mode)
  serial_gen.h
  fnv1a.hpp         FNV-1a 64
  defs.h            APIs não documentadas + offsets do bloco ATA
  spoofer.vcxproj   projeto WDM para o Visual Studio
Tests/
  serial_gen_test.cpp
  run-tests.ps1
Tools/
  DeviceIdProbe.ps1 compara os quatro caminhos de leitura
  install.ps1       instala/remove o serviço de kernel
Ui/
  SpooferGui.csproj interface WinForms (.NET 10)
  DeviceProbe.cs    leitura dos três caminhos
  DriverService.cs  instalação/start/stop via SCM
  MainForm.cs
  build-ui.ps1
build.ps1
```

## Build

Requisitos: Visual Studio com o workload **Desenvolvimento para Desktop com C++** e o Windows
SDK 10.0.26100.

```powershell
.\build.ps1                        # Release
.\build.ps1 -Configuration Debug   # logs via DbgPrint
.\build.ps1 -Sign                  # assina com certificado autoassinado
.\Ui\build-ui.ps1                  # publica build\ui\SpooferGui.exe
```

Se o workload **Windows Driver Kit** estiver instalado no Visual Studio, o script usa MSBuild e
o `spoofer.vcxproj`. Se não estiver, ele baixa uma vez o pacote `Microsoft.Windows.WDK.x64` do
NuGet (cerca de 110 MB, cache em `%LOCALAPPDATA%\spoofer-wdk`) e compila com `cl.exe`/`link.exe`
direto — o caminho usado para validar esta versão.

## Testes

```powershell
.\Tests\run-tests.ps1
```

Os testes compilam o mesmo `serial_gen.cpp` que entra no driver e verificam: preservação de
formato e de caixa, serial hexadecimal continuando hexadecimal, determinismo por boot, valores
distintos por disco, campo fixo de 20 bytes, limites de capacidade (com canário depois do
buffer), serial longo truncado e 5.000 entradas aleatórias.

## Carregar o driver

O driver é um serviço de kernel legado (não é PnP), então é registrado direto no SCM — sem INF.
Para carregar um driver não assinado por uma autoridade confiável:

```powershell
bcdedit /set testsigning on
# reinicie; Secure Boot precisa estar desligado
.\Tools\install.ps1 -Action Install
```

`build.ps1 -Sign` cria um certificado autoassinado, confia nele na máquina (Root e
TrustedPublisher) e assina o `.sys`.

Para conferir:

```powershell
.\Tools\DeviceIdProbe.ps1    # execute como administrador
Get-CimInstance Win32_DiskDrive | Select-Object Index, Model, SerialNumber
```

O jeito certo de ver o efeito é anotar o serial do WMI **antes** de carregar o driver e comparar
depois: o WMI lê pelo mesmo `IOCTL_STORAGE_QUERY_PROPERTY`, então ele também passa a mostrar o
valor falsificado. O `DeviceIdProbe.ps1` mostra lado a lado o que cada caminho devolve e acusa
qualquer divergência entre eles.

Para remover:

```powershell
.\Tools\install.ps1 -Action Uninstall
```

## Interface gráfica

```powershell
.\Ui\build-ui.ps1        # gera build\ui\SpooferGui.exe
```

Um executável único, dependente do .NET 10 Desktop Runtime. O app pede elevação pelo manifesto
(`requireAdministrator`) — necessário tanto para abrir `\\.\PhysicalDriveN` quanto para falar
com o SCM — e procura o `spoofer.sys` em `build\x64\Release` e `build\x64\Debug` (ou no botão
"Procurar...").

A janela mostra:

* o estado do serviço (não instalado / parado / em execução) e qual `spoofer.sys` está em uso;
* uma linha por disco com o serial lido por **StorageProperty**, **SMART** e **ATA pass-through**;
* a coluna **Situação**: `consistente` quando os caminhos concordam, `divergente` quando não,
  `parcial` quando só um deles respondeu (NVMe, por exemplo, não responde ATA pass-through);
* os botões **Atualizar**, **Novo serial (reiniciar driver)**, **Instalar/iniciar**, **Parar**
  e **Remover**, com o resultado de cada ação no registro.

Como a semente do serial inclui o horário de carga do driver, **parar e iniciar gera um serial
diferente** — é o que o botão "Novo serial" faz. Clique com o botão direito em uma célula para
copiar o valor.

## Compatibilidade

* Windows 10 2004 (build 19041) ou superior, x64 — o driver usa `ExAllocatePool2`.
* O binário precisa ser assinado para carregar com o Secure Boot ligado.
* A interface exige o .NET 10 Desktop Runtime (o build.ps1 não precisa dele).
* `DbgPrint` só aparece na build Debug (`-Configuration Debug`); veja com DebugView ou WinDbg.

## Limitações e notas

* O serial falsificado não é derivado de nenhum serial real de outro computador: é aleatório
  dentro do formato original.
* Todos os discos recebem um valor diferente entre si, porque a semente inclui o hash do serial
  original.
* O driver não altera o serial na camada de hardware: qualquer leitura que não passe por
  `\Driver\Disk` (ver tabela de cobertura) continua vendo o valor real.
* O hook é global para todos os discos, mas não toca em nenhum outro driver.
* `SL_INVOKE_ON_ERROR` e `SL_INVOKE_ON_CANCEL` também são registrados para liberar o contexto
  quando a requisição falha ou é cancelada.

## Aviso

Estudo de mecanismos de HWID e de filtragem de IRP em kernel mode. Burla de banimento em
plataformas e anticheats é responsabilidade de quem usa.
