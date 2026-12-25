using System;
using System.Collections.Generic;

namespace STL.Editor
{
    // Signatures follow STL's space-separated syntax. The native API descriptions
    // are derived from the corresponding docs/STL-*.md tables. No code is executed.
    internal static class EditorBuiltinCatalog
    {
        internal static readonly Dictionary<string, EditorSignature> Entries = Build();

        private static Dictionary<string, EditorSignature> Build()
        {
            var entries = new Dictionary<string, EditorSignature>(StringComparer.Ordinal);
            foreach (string line in Data.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] fields = line.Split(new[] { '|' }, 3);
                entries.Add(fields[0], new EditorSignature(fields[0], fields[1], fields[2]));
            }
            return entries;
        }

        private const string Data = @"
GetCurrentProcessId||Повертає ідентифікатор поточного процесу.
GetCurrentThreadId||Повертає ідентифікатор поточного потоку.
GetTickCount64||Мілісекунди від запуску Windows.
Sleep|ms|Призупиняє поточний потік на заданий час у мс.
addToArr|array value|Додає елемент наприкінці масиву.
appendText|path text|Доповнює файл текстом.
arrGet|array index ...|Читає елемент за одним або кількома індексами.
arrGetArray|array index ...|Читає вкладений масив.
arrGetString|array index ...|Читає текстовий елемент масиву.
arrSet|array index ... value|Записує значення за одним або кількома індексами.
arrayByteSize|array|uint64 payload size, in bytes
arrayToMem|array|uint64 address of an independently allocated copy
arrayWriteMem|array address capacity|uint64 count of bytes copied into existing buffer
asm64|input instruction ...|Виконує машинний блок із вхідним числом; Native x64.
atomicCompareExchange16|address expected replacement|Observed previous word; replacement is written only if previous == expected
atomicCompareExchange32|address expected replacement|Observed previous word; replacement is written only if previous == expected
atomicCompareExchange64|address expected replacement|Observed previous word; replacement is written only if previous == expected
atomicCompareExchange8|address expected replacement|Observed previous word; replacement is written only if previous == expected
atomicExchange16|address value|Previous word
atomicExchange32|address value|Previous word
atomicExchange64|address value|Previous word
atomicExchange8|address value|Previous word
atomicFence||Бар'єр пам'яті MFENCE.
atomicFetchAdd16|address value|Previous word; memory += value
atomicFetchAdd32|address value|Previous word; memory += value
atomicFetchAdd64|address value|Previous word; memory += value
atomicFetchAdd8|address value|Previous word; memory += value
atomicFetchAnd16|address mask|Previous word; memory AND mask
atomicFetchAnd32|address mask|Previous word; memory AND mask
atomicFetchAnd64|address mask|Previous word; memory AND mask
atomicFetchAnd8|address mask|Previous word; memory AND mask
atomicFetchOr16|address mask|Previous word; memory OR mask
atomicFetchOr32|address mask|Previous word; memory OR mask
atomicFetchOr64|address mask|Previous word; memory OR mask
atomicFetchOr8|address mask|Previous word; memory OR mask
atomicFetchSub16|address value|Previous word; memory -= value
atomicFetchSub32|address value|Previous word; memory -= value
atomicFetchSub64|address value|Previous word; memory -= value
atomicFetchSub8|address value|Previous word; memory -= value
atomicFetchXor16|address mask|Previous word; memory XOR mask
atomicFetchXor32|address mask|Previous word; memory XOR mask
atomicFetchXor64|address mask|Previous word; memory XOR mask
atomicFetchXor8|address mask|Previous word; memory XOR mask
atomicLoad16|address|Current word
atomicLoad32|address|Current word
atomicLoad64|address|Current word
atomicLoad8|address|Current word
atomicStore16|address value|Written value
atomicStore32|address value|Written value
atomicStore64|address value|Written value
atomicStore8|address value|Written value
band|a b|Побітове І.
binClose|file|uint1 (1 on success)
binFlush|file|uint1 (1 on success)
binOpen|path mode|uint64 FILE* handle
binRead|file buffer count|uint64 bytes actually read
binSeek|file offset origin|uint64 new position
binSize|path|uint64 file size
binTell|file|uint64 current position
binWrite|file buffer count|uint64 bytes written
bitByteSwap16|x|Reverse the byte order; identity for 8 bits
bitByteSwap32|x|Reverse the byte order; identity for 8 bits
bitByteSwap64|x|Reverse the byte order; identity for 8 bits
bitByteSwap8|x|Reverse the byte order; identity for 8 bits
bitClz16|x|Leading zero count in 16 bits; zero returns N
bitClz32|x|Leading zero count in 32 bits; zero returns N
bitClz64|x|Leading zero count in 64 bits; zero returns N
bitClz8|x|Leading zero count in 8 bits; zero returns N
bitCtz16|x|Trailing zero count; zero returns N
bitCtz32|x|Trailing zero count; zero returns N
bitCtz64|x|Trailing zero count; zero returns N
bitCtz8|x|Trailing zero count; zero returns N
bitPopCount16|x|Number of set bits
bitPopCount32|x|Number of set bits
bitPopCount64|x|Number of set bits
bitPopCount8|x|Number of set bits
bitRotl16|x count|Rotate left by count modulo N
bitRotl32|x count|Rotate left by count modulo N
bitRotl64|x count|Rotate left by count modulo N
bitRotl8|x count|Rotate left by count modulo N
bitRotr16|x count|Rotate right by count modulo N
bitRotr32|x count|Rotate right by count modulo N
bitRotr64|x count|Rotate right by count modulo N
bitRotr8|x count|Rotate right by count modulo N
bnot|value|Побітова інверсія.
bor|a b|Побітове АБО.
bshl|value count|Зсув бітів ліворуч.
bshr|value count|Зсув бітів праворуч.
bxor|a b|Побітове виключне АБО.
clockFrequency||uint64 counter ticks per second
clockTicks||uint64 monotonic performance counter ticks
comptime|expression|Обчислює константний вираз під час компіляції (після патча comptime).
copy|source destination|Копіює файл.
cos|angle|Косинус кута в радіанах.
cpuPause||Підказка PAUSE для циклу активного очікування.
createDir|path|Створює один каталог. Батьківський каталог має існувати
del|path|Видаляє файл.
dims|array|Масив розмірів вимірів.
each|array callback|Викликає callback для кожного елемента; import stl stlfunctional.
encode|text target|Перекодовує текст у задане кодування (патч текстових масивів).
encoding|value|Повертає ідентифікатор кодування (патч текстових масивів).
eventCreate|manualReset initialState|uint64 token; two uint1 arguments
eventReset|token|uint1 1; clear event
eventSet|token|uint1 1; signal event
existsDir|path|1 для каталогу
existsFile|path|Перевіряє існування файла.
existsPath|path|1 для доступного файлу або каталогу
extern|alias dll export returnType argTypes ...|Оголошує функцію DLL; типи та імена — рядкові літерали.
filter|array callback|Зберігає елементи, для яких callback повертає істину; import stl stlfunctional.
fsError||Код останньої помилки цих операцій, початково 0
gcBudgetBytes||Накопичена вага виділень після останнього проходу
gcCollect||Явно запускає збирання сміття.
gcCollections||Кількість завершених проходів з усіх причин
gcCompleted||uint64 — Найбільший номер, охоплений завершеним проходом, спочатку 0
gcDisable||Стан до вимкнення — Головний потік
gcEnable||Стан до ввімкнення — Головний потік
gcEnabled||Поточний стан — Будь-який потік
gcFreedBytes||Усього звільнено від початку програми
gcLastFreedBytes||Звільнено останнім проходом, включно із заголовками
gcLiveBytes||Повертає обсяг живих керованих даних у байтах.
gcLiveObjects||Кількість керованих блоків, які ще не звільнено
gcPeakBytes||Максимальний одночасний обсяг керованих блоків із заголовками
gcPending||uint1 — Ознака необроблених запитів на момент перевірки
gcPoll||uint1 — Головний потік виконує один прохід за наявності запитів і повертає 1. Інакше повертає 0
gcRequest||uint64 — Атомарно видає наступний номер від 1. Не чекає на GC
gcRequested||uint64 — Останній виданий номер, спочатку 0
gcSetThreshold|n|Змінює поріг у байтах і повертає попередній
gcThreshold||Поріг автоматичного запуску, початково 8 МіБ
httpsAddHeader|session line|uint1 success; add or replace one request header
httpsAvailable|session|int64 currently available body bytes, or -1 on failure; may block
httpsClose|session|uint1 success; failed close retains token for retry
httpsCloseAll||uint64 number closed; fatal if a close fails
httpsCount||uint64 live requests
httpsError||uint32 cached WinHTTP/Win32 error, zero after successful I/O/close
httpsHeader|session name buffer capacity|int64 bytes written excluding NUL, or -1
httpsHeaderSize|session name|int64 bytes needed for named response header (including UTF-16 NUL), or -1
httpsHeaders|session buffer capacity|int64 bytes written excluding NUL, or -1
httpsHeadersSize|session|int64 bytes needed for all response headers (including UTF-16 NUL), or -1
httpsOpen|host port method path|uint64 request token, 0 on OS failure
httpsRead|session buffer count|int64 body bytes read, 0 at EOF, -1 on failure
httpsSend|session buffer count|uint1 success; send the entire body and receive response headers
httpsSetTimeouts|session resolve connect send receive|uint1 success
httpsStatus|session|int32 HTTP status, -1 when no usable response is available
input||Читає рядок із консолі.
ipv4|a b c d|uint32 IPv4 address in host order (four uint8 octets)
ipv6Endpoint|text port scope output|uint1: parse an IPv6 literal and write one endpoint record; 0 on invalid text/API failure
ipv6Text|endpoint|String: IPv6 address only; empty string on OS failure
len|value|Довжина масиву або тексту.
map|array callback|Перетворює кожний елемент масиву; import stl stlfunctional.
memAlloc|size|Виділяє обнулену пам'ять і повертає адресу.
memBase|address|uint64 base of the live block, or 0
memCheck|address count|uint64 input address after validation, or runtime error
memClone|address size|uint64 address — Independent allocation with an exact byte-for-byte copy; size 1..64 MiB
memCompare|a b count|Порівнює два блоки байтів, повертає -1, 0 або 1.
memContains|address count|uint1 whether the full range is in a live block
memCopy|destination source count|Копіює count байтів, допускає перекриття.
memCount|address byte count|Підраховує збіги в ділянці пам'яті.
memEqual|a b count|Перевіряє рівність двох блоків байтів.
memFill|address byte count|Заповнює count байтів значенням byte.
memFind|address byte count|Шукає перший збіг; повертає зсув або максимальний uint64.
memFindLast|address byte count|Шукає останній збіг; повертає зсув або максимальний uint64.
memFree|address|Звільняє виділений блок пам'яті за початковою адресою.
memLiveBytes||uint64 sum of live manual payload bytes
memLiveCount||uint64 number of live manual blocks
memLoad16|address|Читає беззнакове 16-бітне число за адресою (little-endian).
memLoad16BE|address|Читає беззнакове 16-бітне число за адресою (big-endian).
memLoad32|address|Читає беззнакове 32-бітне число за адресою (little-endian).
memLoad32BE|address|Читає беззнакове 32-бітне число за адресою (big-endian).
memLoad64|address|Читає беззнакове 64-бітне число за адресою (little-endian).
memLoad64BE|address|Читає беззнакове 64-бітне число за адресою (big-endian).
memLoad8|address|Читає беззнакове 8-бітне число за адресою (little-endian).
memLoadI16|address|Читає знакове 16-бітне число за адресою (little-endian).
memLoadI16BE|address|Читає знакове 16-бітне число за адресою (big-endian).
memLoadI32|address|Читає знакове 32-бітне число за адресою (little-endian).
memLoadI32BE|address|Читає знакове 32-бітне число за адресою (big-endian).
memLoadI64|address|Читає знакове 64-бітне число за адресою (little-endian).
memLoadI64BE|address|Читає знакове 64-бітне число за адресою (big-endian).
memLoadI8|address|Читає знакове 8-бітне число за адресою (little-endian).
memRealloc|address newSize|uint64 address — CRT realloc; address may be 0; size 1..64 MiB
memRemaining|address|uint64 bytes from address to block end, or 0
memReverse|address count|Розвертає порядок байтів на місці.
memSize|address|uint64 total block size, or 0
memSlice|address offset count|uint64 address+offset within the same block
memStore16|address value|Записує беззнакове 16-бітне число за адресою (little-endian).
memStore16BE|address value|Записує беззнакове 16-бітне число за адресою (big-endian).
memStore32|address value|Записує беззнакове 32-бітне число за адресою (little-endian).
memStore32BE|address value|Записує беззнакове 32-бітне число за адресою (big-endian).
memStore64|address value|Записує беззнакове 64-бітне число за адресою (little-endian).
memStore64BE|address value|Записує беззнакове 64-бітне число за адресою (big-endian).
memStore8|address value|Записує беззнакове 8-бітне число за адресою (little-endian).
memStoreI16|address value|Записує знакове 16-бітне число за адресою (little-endian).
memStoreI16BE|address value|Записує знакове 16-бітне число за адресою (big-endian).
memStoreI32|address value|Записує знакове 32-бітне число за адресою (little-endian).
memStoreI32BE|address value|Записує знакове 32-бітне число за адресою (big-endian).
memStoreI64|address value|Записує знакове 64-бітне число за адресою (little-endian).
memStoreI64BE|address value|Записує знакове 64-бітне число за адресою (big-endian).
memStoreI8|address value|Записує знакове 8-бітне число за адресою (little-endian).
memToArray|address capacity count typedZero|Managed, rank-one packed integer array
move|source destination|Переміщує файл.
mutexCreate||uint64 token; initially unowned
mutexRelease|token|uint1 1; release one acquisition by its owner
nativeRdtsc||Читає лічильник тактів процесора RDTSC.
netAsyncAccept|listener|Submit one AcceptEx without waiting for application data
netAsyncAddress4|op|int64 first IPv4 in host order on success, otherwise -1
netAsyncAddress6|op output|uint1, writes the first IPv6 result with port zero
netAsyncAttach|tcpOrUdp|uint64 socket token, 0 failure; consumes old token
netAsyncBytes|op|uint32 bytes on successful completion, otherwise 0
netAsyncCancel|op|uint1 request accepted (not proof of cancellation)
netAsyncClose|socket|uint1 close if no retained operations
netAsyncCloseAll||uint64 closed sockets; drains completions, frees buffers and port
netAsyncConnect4|ip port|Submit ConnectEx on a new socket bound to a wildcard local address
netAsyncConnect6|endpoint|uint64 TCP connect operation, 0 on failure
netAsyncCopy|op buffer capacity|int64 received bytes copied, -1 not successful receive/too small
netAsyncCount||uint64 live IOCP sockets
netAsyncError||uint32 cached immediate API error
netAsyncErrorDomain||uint8 cached error domain
netAsyncKind|op|uint8: 1 send, 2 receive, 3 connect, 4 accept, 5 DNS
netAsyncListen4|ip port backlog|Synchronously create an IOCP listener, uint64 token or 0
netAsyncListen6|endpoint backlog|uint64 TCP listener, 0 on failure
netAsyncOpCount||uint64 all retained operations
netAsyncOpError|op|uint32 completion error, 0 while pending/on success
netAsyncPending||uint64 operations whose completion has not been dequeued
netAsyncPort|listener|int64 bound port, or -1 on OS error
netAsyncRecv|socket capacity|uint64 receive operation token, 0 submission failure
netAsyncRecvFrom|socket capacity|uint64 receive operation, 0 on failure
netAsyncRelease|op|uint1 release of a dequeued operation
netAsyncResolve4|host|Submit a name or numeric address for resolution
netAsyncResolve6|host|uint64 DNS operation, 0 on submission failure
netAsyncSend|socket buffer count|uint64 send operation token, 0 submission failure
netAsyncSendTo4|socket data count ip port|uint64 send operation, 0 on failure
netAsyncSendTo6|socket data count endpoint|uint64 send operation, 0 on failure
netAsyncSender4|op|int64 host-order IPv4 or -1
netAsyncSender6|op output|uint1, writes the IPv6 sender endpoint on success
netAsyncSenderPort|op|int64 sender port for either family or -1
netAsyncSocket|op|uint64 owning socket token for send/receive, 0 for setup or DNS
netAsyncStatus|op|uint8: 0 pending, 1 success, 2 failed, 3 canceled
netAsyncTake|op|Transfer a successful connect/accept result once, uint64 socket token or 0
netAsyncTlsAccept|handle id|uint64 operation token or zero
netAsyncTlsAccept13|handle id|uint64 operation token or zero
netAsyncTlsErrorDomain|op|uint8 domain for a dequeued TLS result
netAsyncTlsPending|socket|uint64 remaining buffered plaintext bytes
netAsyncTlsProtocol|socket|uint32 negotiated flag, 2048 or 8192
netAsyncTlsRead|socket capacity|uint64 read operation, capacity 1 to 1048576
netAsyncTlsSetTimeouts|socket sendMs receiveMs|uint1, set positive per-call timeouts up to INT_MAX
netAsyncTlsShutdown|socket|uint64 operation attempting close_notify and transport release
netAsyncTlsUpgrade|socket host|uint64 handshake operation requiring TLS 1.2
netAsyncTlsUpgrade13|socket host|uint64 handshake operation requiring TLS 1.3
netAsyncTlsWrite|socket data bytes|uint64 write operation, private plaintext snapshot
netAsyncUdp4|ip port|uint64 bound IPv4 UDP socket, 0 on failure
netAsyncUdp6|endpoint|uint64 bound IPv6 UDP socket, 0 on failure
netAsyncWait|milliseconds|uint64 completed operation token, 0 no packet/error
netAsyncWaitMany|output capacity timeoutMs|uint32 number of completed tokens written
netFamily|handle|uint8: 4 or 6, for TCP or UDP
netPollMany|records count timeoutMs|int32 number of ready TCP/UDP records, or -1
netResolve6|host output capacity|int32: number of IPv6 endpoints written, or -1
netSetV6Only|handle enabled|uint1: set IPV6_V6ONLY on an IPv6 TCP or UDP socket
parallelMap|worker array workers|Паралельно застосовує функцію до масиву.
parallelPair|worker a b|Викликає однопараметрову функцію паралельно для двох значень; повертає масив результатів.
pathAttributes|path|Маска атрибутів Win32 або 0 при помилці
pathHidden|path|Ознака прихованого об’єкта
pathKind|path|1 для файлу, 2 для каталогу, 0 при помилці запиту
pathReadOnly|path|Атрибут лише для читання. Права доступу перевіряються окремо
pathReparse|path|Ознака точки повторної обробки, зокрема символьного посилання
ptrAlignDown|address alignment|Округляє адресу вниз до заданого вирівнювання.
ptrAlignUp|address alignment|Округляє адресу вгору до заданого вирівнювання.
ptrCheckedIndex|address index stride|uint64 address+index*stride, whole stride must fit
ptrIndex|base index stride|uint64 checked address base + index * stride
rawStruct|name packing field type count ...|Оголошує нативну структуру; після name і packing — трійки полів.
rawUnion|name packing field type count ...|Оголошує нативне об'єднання; поля займають спільну пам'ять.
readf|path|Читає текст із файла.
reduce|array callback initial|Згортає масив у значення; callback(accumulator element); import stl stlfunctional.
removeDir|path|Видаляє порожній каталог без рекурсивного обходу
semaphoreCreate|initial maximum|uint64 token; uint32 initial and maximum
semaphoreRelease|token amount|uint32 previous count; positive uint32 amount
shape|array|Масив розмірів вимірів (псевдонім dims).
sharedAlloc|n|Ідентифікатор нульового блока розміром 1–67 108 864 байти
sharedBytes||Сумарний розмір блоків без службових даних
sharedClone|h|Незалежна копія видимої ділянки
sharedCompareExchange16|h offset expected value|Якщо старе число дорівнює expected, записує value. Повертає старе число
sharedCompareExchange32|h offset expected value|Якщо старе число дорівнює expected, записує value. Повертає старе число
sharedCompareExchange64|h offset expected value|Якщо старе число дорівнює expected, записує value. Повертає старе число
sharedCompareExchange8|h offset expected value|Якщо старе число дорівнює expected, записує value. Повертає старе число
sharedContains|h offset n|Чи поміщаються n байтів. Нульова довжина дозволена на кінці
sharedCopy|dst dstOffset src srcOffset n|Копіює n байтів із підтримкою перекриття, повертає n
sharedCount||Кількість блоків
sharedExchange16|h offset value|Замінює й повертає попереднє число
sharedExchange32|h offset value|Замінює й повертає попереднє число
sharedExchange64|h offset value|Замінює й повертає попереднє число
sharedExchange8|h offset value|Замінює й повертає попереднє число
sharedFetchAdd16|handle offset value|Атомарна операція Add над спільним 16-бітним числом; повертає попереднє значення.
sharedFetchAdd32|handle offset value|Атомарна операція Add над спільним 32-бітним числом; повертає попереднє значення.
sharedFetchAdd64|handle offset value|Атомарна операція Add над спільним 64-бітним числом; повертає попереднє значення.
sharedFetchAdd8|handle offset value|Атомарна операція Add над спільним 8-бітним числом; повертає попереднє значення.
sharedFetchAnd16|handle offset value|Атомарна операція And над спільним 16-бітним числом; повертає попереднє значення.
sharedFetchAnd32|handle offset value|Атомарна операція And над спільним 32-бітним числом; повертає попереднє значення.
sharedFetchAnd64|handle offset value|Атомарна операція And над спільним 64-бітним числом; повертає попереднє значення.
sharedFetchAnd8|handle offset value|Атомарна операція And над спільним 8-бітним числом; повертає попереднє значення.
sharedFetchOr16|handle offset value|Атомарна операція Or над спільним 16-бітним числом; повертає попереднє значення.
sharedFetchOr32|handle offset value|Атомарна операція Or над спільним 32-бітним числом; повертає попереднє значення.
sharedFetchOr64|handle offset value|Атомарна операція Or над спільним 64-бітним числом; повертає попереднє значення.
sharedFetchOr8|handle offset value|Атомарна операція Or над спільним 8-бітним числом; повертає попереднє значення.
sharedFetchSub16|handle offset value|Атомарна операція Sub над спільним 16-бітним числом; повертає попереднє значення.
sharedFetchSub32|handle offset value|Атомарна операція Sub над спільним 32-бітним числом; повертає попереднє значення.
sharedFetchSub64|handle offset value|Атомарна операція Sub над спільним 64-бітним числом; повертає попереднє значення.
sharedFetchSub8|handle offset value|Атомарна операція Sub над спільним 8-бітним числом; повертає попереднє значення.
sharedFetchXor16|handle offset value|Атомарна операція Xor над спільним 16-бітним числом; повертає попереднє значення.
sharedFetchXor32|handle offset value|Атомарна операція Xor над спільним 32-бітним числом; повертає попереднє значення.
sharedFetchXor64|handle offset value|Атомарна операція Xor над спільним 64-бітним числом; повертає попереднє значення.
sharedFetchXor8|handle offset value|Атомарна операція Xor над спільним 8-бітним числом; повертає попереднє значення.
sharedFill|h offset byte n|Заповнює n байтів, повертає n
sharedHandles||Кількість активних посилань, включно з ділянками
sharedLoad16|h offset|Читає число
sharedLoad32|h offset|Читає число
sharedLoad64|h offset|Читає число
sharedLoad8|h offset|Читає число
sharedRefs|h|Кількість усіх посилань на вихідний блок
sharedRelease|h|1 за успіху, 0 для нечинного ідентифікатора
sharedRetain|h|Нове посилання на ту саму ділянку
sharedSize|h|Довжина видимої ділянки
sharedSlice|h offset n|Нове посилання на непорожню підділянку без копіювання
sharedStore16|h offset value|Записує і повертає value
sharedStore32|h offset value|Записує і повертає value
sharedStore64|h offset value|Записує і повертає value
sharedStore8|h offset value|Записує і повертає value
sharedValid|h|Чи існує посилання
sin|angle|Синус кута в радіанах.
sizeof|value|Розмір даних у байтах (uint64); для іменованої структури — її розмір.
stringToArray|text|Перетворює текст на масив символів.
structAddr|base name field|uint64 field address
structAlign|name|uint64 record alignment
structAlloc|name count|uint64 address of zero-initialized records
structAt|base name index|uint64 address of record at index
structBitsRead|base name field bitOffset bitCount|Читає бітове поле беззнакового числа.
structBitsWrite|base name field bitOffset bitCount value|Записує бітове поле беззнакового числа.
structCheck|address name|uint64 address if a complete raw record fits
structCheckedAt|address name index|uint64 indexed record address if the record fits
structElemAddr|base name field index|uint64 element address
structElemRead|base name field index|scalar element value
structElemWrite|base name field index value|converted scalar element value
structFieldCount|name field|uint64 number of elements
structFieldSize|name field|uint64 field byte width
structFieldStride|name field|uint64 bytes per element
structOffset|name field|uint64 byte offset
structRead|base name field|Value with the declared scalar type
structSize|name|uint64 total record bytes, including padding
structWrite|base name field value|Written value, in the declared type
syncClose|token|uint1 1; close one object
syncCloseAll||uint64 number of synchronization objects closed
syncCount||uint64 number of live synchronization objects
syncPoll|token|uint8 status; same as syncWait(token 0)
syncWait|token milliseconds|uint8 status (see below); uint32 milliseconds
tan|angle|Тангенс кута в радіанах.
tcpAccept|socket|uint64 connected socket token, or 0 on OS failure
tcpBind|socket ip port|uint1: 1 success, 0 OS failure
tcpBind6|socket endpoint|uint1 bind success / failure
tcpClose|socket|uint1: 1 success (consumes token), 0 OS failure (retains token)
tcpCloseAll||uint64 number of TCP sockets closed; fatal if any close fails
tcpConnect|socket ip port|uint1: 1 success, 0 OS failure
tcpConnect6|socket endpoint|uint1 connect/default-peer success / failure
tcpCount||uint64 number of live TCP socket tokens
tcpError||int32 cached Winsock error (0 if none)
tcpListen|socket backlog|uint1: 1 success, 0 OS failure
tcpLocalAddress|socket|int64 IPv4 address (0..4294967295), or -1
tcpLocalEndpoint6|socket output|uint1: write TCP local/peer endpoint
tcpLocalPort|socket|int32 port (0..65535), or -1
tcpOpen||uint64 socket token, or 0 on OS failure
tcpOpen6||uint64 socket token, or 0 on failure
tcpPeerAddress|socket|int64 remote IPv4 address, or -1
tcpPeerEndpoint6|socket output|uint1: write TCP local/peer endpoint
tcpPeerPort|socket|int32 remote port, or -1
tcpPendingBytes|socket|int64 queued readable bytes (0..4294967295), or -1
tcpPoll|socket mask milliseconds|int32 readiness mask, 0 timeout, or -1 OS error
tcpPollMany|buffer count milliseconds|int32 number of records with nonzero readiness, 0 timeout, or -1 OS error
tcpReceive|socket buffer count|int32 actual bytes read, 0 EOF, or -1
tcpResolve4|host|int64 first IPv4 address in host order, or -1
tcpResolveAll4|host buffer capacity|int32 count of IPv4 addresses copied to buffer, or -1
tcpSend|socket buffer count|int32 actual bytes sent, or -1
tcpSetBlocking|socket enabled|uint1: 1 success, 0 OS failure. enabled is uint1 (1 blocking, 0 nonblocking)
tcpSetKeepAlive|socket enabled|uint1 success/failure; uint1 flag for SO_KEEPALIVE
tcpSetNoDelay|socket enabled|uint1 success/failure; uint1 flag for TCP_NODELAY
tcpSetReceiveTimeout|socket timeoutMs|uint1: 1 success, 0 OS failure
tcpSetSendTimeout|socket timeoutMs|uint1: 1 success, 0 OS failure
tcpShutdown|socket direction|uint1: 1 success, 0 OS failure
tcpSocketError|socket|int32 socket-specific SO_ERROR (0 no pending error), or -1 if query fails
textBytes|value|Створює копію байтів без кодування (патч текстових масивів).
textChar|text index|Повертає BMP-символ за індексом UTF-16 (патч текстових масивів).
textLength|text|Кількість кодових одиниць UTF-16 (патч текстових масивів).
threadCount||uint64 number of unjoined threads, including finished threads
threadId||uint32 Windows thread ID of the caller
threadJoin|token|uint64 result, waits indefinitely and consumes the token
threadJoinAll||uint64 number of remaining tokens joined; results discarded
threadNetBuffer||Адреса приватного мережевого буфера робочого потоку.
threadNetCapacity||Розмір приватного мережевого буфера потоку (65536 байтів).
threadReady|token|uint1: nonblocking threadWait(token 0)
threadReadyAll||Same as threadWaitAll(0)
threadReadyAny||Same as threadWaitAny(0)
threadResult|token|Wait indefinitely and read the full uint64 result, retaining the token
threadSleep|milliseconds|uint64 zero; delay in 0..60000 ms (zero yields)
threadStart|worker [a] [b] [c] [d]|Створює робочий потік; ім'я функції — рядковий літерал, від 0 до 4 аргументів.
threadWait|token milliseconds|uint1: 1 if finished, 0 if timed out
threadWaitAll|ms|uint1, 1 if all finished or the group is empty, 0 on timeout
threadWaitAny|ms|uint64 token of a finished worker, 0 on timeout or empty group
tlsAccept|peer id|uint64 TLS token or zero
tlsAccept13|peer id|uint64 TLS token or zero
tlsClose|tls|uint1, attempts graceful TLS shutdown then releases resources
tlsCloseAll||uint64 number of released connections; immediate transport cleanup
tlsCount||uint64 occupied TLS slots
tlsError||uint32 cached error code
tlsErrorDomain||uint8 error domain
tlsIsServer|session|1 для вхідної TLS-сесії сервера, 0 для клієнтської.
tlsPending|tls|uint64 bytes in the private decrypted buffer, not queued ciphertext
tlsProtocol|tls|uint32 Schannel negotiated protocol flag, currently 2048 (TLS 1.2 client)
tlsRead|tls buffer capacity|int64 decrypted bytes, 0 verified peer shutdown, -1 failure
tlsServerReady|id|uint1, local lookup, validity and inbound credential acquisition
tlsServerReady13|id|uint1, local lookup, validity and inbound credential acquisition
tlsSetTimeouts|tls send receive|uint1, 1 success / 0 failure
tlsUpgrade|tcp hostname|uint64 TLS token, 0 on failure; consumes TCP token
tlsUpgrade13|tcp host|synchronous TLS 1.3 variant of tlsUpgrade, consumes ordinary TCP token
tlsWrite|tls buffer count|int64 entire plaintext count, -1 failure
toNum|value|Перетворює значення на число.
tryCopyFile|from to|Копіює файл без перезапису
tryDeleteFile|path|Видаляє файл. За відсутності файлу повертає 0
tryMovePath|from to|Переміщує або перейменовує файл чи каталог без заміни цілі
udpBind|socket ip port|uint1 success (1) / OS failure (0)
udpBind6|socket endpoint|uint1 bind success / failure
udpBlockSource4|socket group source local|Block a source in an all-sources membership
udpBlockSource6|socket groupEndpoint sourceEndpoint|Block a source
udpClose|socket|uint1; success consumes token, failure retains token
udpCloseAll||uint64 count of UDP sockets closed; fatal on close failure
udpConnect|socket ip port|uint1; set the default peer, no connection handshake
udpConnect6|socket endpoint|uint1 connect/default-peer success / failure
udpCount||uint64 live UDP sockets
udpError||int32 cached last Winsock API error
udpExclusiveAddressUse|socket|uint1 (both families)
udpJoin4|socket group local|Join all sources in an IPv4 multicast group
udpJoin6|socket groupEndpoint|Join all sources in an IPv6 multicast group
udpJoinSource4|socket group source local|Join only the indicated source
udpJoinSource6|socket groupEndpoint sourceEndpoint|Join a source-specific group
udpLeave4|socket group local|Leave that membership
udpLeave6|socket groupEndpoint|Leave that membership
udpLeaveSource4|socket group source local|Leave the source-specific membership
udpLeaveSource6|socket groupEndpoint sourceEndpoint|Leave the source-specific membership
udpLocalAddress|socket|int64 IPv4 address, or -1
udpLocalEndpoint6|socket output|uint1: write UDP local/peer endpoint
udpLocalPort|socket|int32 port, or -1
udpMulticastHops6|socket|uint8 (0..255)
udpMulticastInterface4|socket|Set address/encoded index/default 0; get host-order interface index
udpMulticastInterface6|socket|uint32 host-order index; 0 default
udpMulticastLoop4|socket|uint1 (0/1)
udpMulticastLoop6|socket|uint1 (0/1)
udpMulticastTtl4|socket|uint8 (0..255)
udpOpen||uint64 socket token, or 0 on OS failure
udpOpen6||uint64 socket token, or 0 on failure
udpPeerAddress|socket|int64 IPv4 address, or -1
udpPeerEndpoint6|socket output|uint1: write UDP local/peer endpoint
udpPeerPort|socket|int32 port, or -1
udpPendingBytes|socket|int64 FIONREAD result, or -1
udpPoll|socket mask timeoutMs|int32 readiness mask, 0 timeout, or -1
udpPollMany|records count timeoutMs|int32 number of ready UDP records, or -1
udpReceive|socket buffer count|int32 bytes received, or -1
udpReceiveFrom|socket buffer count|int32 bytes received; records source endpoint, or -1
udpReceiveFrom6|socket buffer count|int32 received bytes, or -1; saves sender endpoint
udpReuseAddress|socket|uint1 (both families)
udpSend|socket buffer count|int32 bytes sent to default peer, or -1
udpSendTo|socket buffer count ip port|int32 bytes sent to specified endpoint, or -1
udpSendTo6|socket buffer count endpoint|int32 sent bytes, or -1
udpSenderAddress|socket|int64 last successful recvfrom source IPv4 address, or -1
udpSenderEndpoint6|socket output|uint1: copy saved IPv6 sender endpoint, or 0 if unavailable
udpSenderPort|socket|int32 last successful recvfrom source port, or -1
udpSetBlocking|socket enabled|uint1; 1 blocking, 0 nonblocking
udpSetBroadcast|socket enabled|uint1; explicitly enable/disable SO_BROADCAST
udpSetExclusiveAddressUse|socket enabled|uint1 (both families)
udpSetMulticastHops6|socket hops|uint8 (0..255)
udpSetMulticastInterface4|socket local|Set address/encoded index/default 0; get host-order interface index
udpSetMulticastInterface6|socket index|uint32 host-order index; 0 default
udpSetMulticastLoop4|socket enabled|uint1 (0/1)
udpSetMulticastLoop6|socket enabled|uint1 (0/1)
udpSetMulticastTtl4|socket ttl|uint8 (0..255)
udpSetReceiveTimeout|socket timeoutMs|uint1; uint32 milliseconds, 0 disables timeout
udpSetReuseAddress|socket enabled|uint1 (both families)
udpSetSendTimeout|socket timeoutMs|uint1; uint32 milliseconds, 0 disables timeout
udpSocketError|socket|int32 SO_ERROR value, or -1 if query fails
udpUnblockSource4|socket group source local|Remove the block
udpUnblockSource6|socket groupEndpoint sourceEndpoint|Remove the block
utf16Decode|bytes count|Декодує count кодових одиниць UTF-16LE з масиву байтів.
writef|path|Створює або очищає файл.
";
    }
}
