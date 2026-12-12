# RuCM 298 2D · проверка интеграции

Ветка основана на 2D-последовательности #41 → #43 → #45. В ней нет кода экспериментального 3D из master. Маркер `298.0.0-rucm.integration.1` обозначает сборку для проверки. Артефакты этой ветки не подключены к распространению. Старый скрипт `Tools/rucm_ci.py` описывает границу 297.

## Что запустить

В чистой рабочей копии с подмодулями используйте Windows x64, .NET SDK 10.0.404 с обслуживаемым runtime 10.0.16 и Python 3.13. Для каждого нового прогона выбирайте свободный путь результата.

```powershell
dotnet build RobustToolbox.slnx -c Release
dotnet test RobustToolbox.slnx -c Release --no-build
./Tools/rucm_contract.ps1 -Suite 298
./Tools/rucm_contract.ps1 -Suite render
python -B -m unittest discover -s Tools/rt-infra
python -B -m unittest discover -s Tools -p test_simbench_equivalence.py
python -B Tools/simbench_equivalence.py bin/Benchmarks --out simulation.jsonl
python -B Tools/simbench_equivalence.py bin/Benchmarks --mode stability --scenarios insurgency --ticks 10000 --reps 1 --out stability.jsonl
```

Контент проверяется сборкой Content.Client и Content.Server на ревизии RussianCM `5275e159e142dd2d39026e556c3f0c25369d0a1a`. В отдельной копии инициализируйте RSI.NET и разместите проверяемую версию движка со всеми его подмодулями в RobustToolbox. Основной gitlink контента пока закреплён на `4659b1c8a0d06ccecb3cccdd413f989e7baefdeb`.

### Сравнение с документированной Stable

В примере `../stable` — отдельная чистая копия `309747c2037a34f7d15b8eedd8f996484d09a486` с подмодулями. Проверяйте опубликованный канал отдельно. Скрипт изменяет только проект измерений в этой копии. Библиотека сериализации для эталона берётся из его собственных зависимостей.

```powershell
./Tools/prepare_simbench_reference.ps1 -Reference ../stable
dotnet build ../stable/Robust.Benchmarks -c Release
python -B Tools/simbench_equivalence.py bin/Benchmarks --mode performance --baseline ../stable/bin/Benchmarks --scenarios movers,state-heavy,high-latency,insurgency --reps 5 --ticks 600 --out performance.jsonl
```

Проверка CI использует медианы серий и локальные пороги изменения +3%, +5%, +10% для P50/P95/P99, +5% для серверного шага P50 и аллокаций. Это консервативный сигнал для повторного измерения на свободном узле. У Performance Lab отдельное статистическое правило. В CSV и JSONL не смешивайте прогоны разных рабочих нагрузок. Время клиентского цикла без графики и время отображения кадра измеряются разными стендами.

### Сетевой контракт

Четыре эталона 298 закреплены по исходной #45 (`c056f126a`). Проверка 297 остаётся обязательной и сейчас выявляет три несовпадения. В 53 именах обобщённых типов меняется версия сборки. 251 номер типа совпадает. Дополнительно зарегистрированы MsgMovementShard, acz.prepare_on_startup, net.fragment_movement и net.pvs_unacked_byte_budget. Байты одного контрольного GameState совпадают. Даже успешное короткое соединение со смешанными версиями не подтверждает совместимость всех сообщений контента.

```powershell
dotnet build ../stable/Robust.Client -c Release
dotnet build ../stable/Robust.Server -c Release
./Tools/SnapshotDeliveryProbe/Build.ps1 -Engine (Resolve-Path ../stable).Path -Output "$PWD/probe"
python -B Tools/SnapshotDeliveryProbe/mixed.py --engine . --baseline ../stable --modules probe/module --dotnet (Get-Command dotnet).Source --output mixed
./Tools/rucm_contract.ps1 -Suite 297
```

В каждом направлении контрольный клиент работает напрямую. Клиент другой версии подключается к локальному UDP-ретранслятору с задержкой 32–48 мс в каждом направлении и вероятностью потери 1%. Проверяются 750 тиков сервера и продвижение последнего реально применённого состояния на обоих клиентах. В отчёте сохраняются номера тиков с шагом в 60 клиентских обновлений.

### Границы измерений и откат

- R3 хранит визуальные позы отдельно. `--boundary 1` добавляет один тик вне окна измерений, сравнивает симуляцию и пространственный поиск до интерполяции, затем координаты отрисовки. Обычные хеши после FrameUpdate сохраняются. Рендер дополнительно проверяется тестами координат, границ и индексов. Сравнение изображений RussianCM на реальном GPU требуется отдельно.
- `applied_payload_bytes` — объём сериализованных данных до сжатия, только для применённых состояний. `delta_tick_span` суммирует ширину дельт. Делите её на `applied_states - applied_full`. Фактический трафик измеряет relay Network Performance Lab.
- В режиме stability стенд выполняет минимум заданных тиков и 900 секунд в одном процессе. Раз в 10 секунд записываются RSS, управляемая память, Gen2 и прогресс клиента. Это не заменяет длительную игровую сессию.
- R3, R2, оба пула, плотный индекс и опции RT-INFRA по умолчанию выключены. Для возврата к базовому профилю уберите их переопределения и перезапустите клиент. E3 и плотный индекс применяются при старте. Встраиваемый сервер SimBench разделяет процессные SimOptions с клиентом. Выделенный сервер требует самостоятельной проверки.
- Полный перечень параметров профилей находится в `Tools/rt-infra/profiles.py`. Не снижайте минимумы сцены или покрытия GPU. Камера в тесте масштабирования привязывается после доставки объектов.
- Семь заданий в `.github/workflows/rucm-298.yml` не зависят друг от друга. Отсутствие результата, несовместимость или регрессия не позволяют считать приёмку успешной. Автоматической публикации нет.
