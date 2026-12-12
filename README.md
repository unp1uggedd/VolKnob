# VolKnob

Маленькое приложение для Windows: **крутилка громкости на клавиатуре управляет только Spotify**.
Громкость остальных программ и общая громкость системы не меняются.

*English summary below.*

## Как это работает

1. VolKnob сидит в трее и перехватывает клавиши «громкость +/−».
2. Через Raw Input он видит, **с какого устройства** пришло нажатие. Первое устройство,
   на котором вы покрутите крутилку, запоминается как «крутилка» (по VID:PID).
3. Повороты крутилки меняют громкость Spotify, нажатие на неё выключает и включает звук Spotify. Нажатия громкости с других устройств
   (кнопки на наушниках, мультимедийные клавиши другой клавиатуры, программы)
   передаются в Windows без изменений.

Есть два способа менять громкость Spotify:

| Режим | Что двигается | Что нужно |
|---|---|---|
| **Внутри Spotify** (Web API) | ползунок громкости в самом приложении Spotify | Spotify Premium + свой Client ID (см. ниже) |
| **Микшер Windows** | ползунок Spotify в микшере громкости Windows | ничего, работает сразу |

В режиме «Внутри Spotify» VolKnob сам переходит на микшер, если API сейчас недоступен:
нет интернета, нет Premium или ничего не играет.

## Установка

1. Нужен [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)
   (если его нет, Windows сама предложит скачать при первом запуске).
2. Скачайте `VolKnob.exe` со страницы [Releases](../../releases) и запустите.
3. Покрутите крутилку: появится уведомление «Крутилка найдена».
4. По желанию отметьте в меню трея пункт «Запускать вместе с Windows».

> Если крутилка на вашей клавиатуре переключается между режимами (например, подсветка/громкость),
> переведите её в режим громкости. На AULA F75 для этого нужно зажать крутилку на ~5 секунд.

## Подключение Spotify (режим «Внутри Spotify»)

Spotify не даёт программам менять громкость без ключа разработчика, поэтому каждый
пользователь создаёт своё бесплатное приложение (2 минуты):

1. Откройте <https://developer.spotify.com/dashboard> и нажмите **Create app**.
2. Название и описание могут быть любыми. В поле **Redirect URIs** добавьте
   `http://127.0.0.1:47823/callback`, отметьте **Web API** и сохраните.
3. Скопируйте **Client ID**.
4. В меню VolKnob в трее выберите **Подключить Spotify…**, вставьте Client ID и войдите в Spotify в браузере.

Токен хранится в `%APPDATA%\VolKnob\settings.json`, зашифрованный средствами Windows (DPAPI)
для вашей учётной записи. Client secret не нужен (используется PKCE).

## Меню в трее

- **Устройство с крутилкой**: выбрать другое устройство или определить заново.
- **Режим**: «Внутри Spotify» или «Всегда микшер Windows».
- **Шаг громкости**: 1–10% за щелчок.
- **Пауза**: временно вернуть крутилке обычное поведение.
- **Запускать вместе с Windows**.

## Ограничения

- Устройство с крутилкой определяется по тому, откуда пришло нажатие громкости. Отличить
  крутилку от обычных клавиш громкости на той же клавиатуре нельзя: Windows видит их одинаково.
- Нажатие на крутилку выключает и включает звук только у Spotify. В режиме Web API громкость
  уходит в 0, а при повторном нажатии возвращается прежняя (у API нет отдельного mute). В режиме
  микшера Spotify выключается в микшере Windows.
- В режиме Web API громкость меняется с небольшой задержкой (~0,1–0,3 с), потому что
  запрос идёт через серверы Spotify.
- Пока VolKnob работает, на устройстве-крутилке не меняется общая громкость системы.
  Чтобы её поменять, используйте значок динамика в трее или **Паузу**.

## Сборка из исходников

```powershell
dotnet publish src/VolKnob -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

---

## English

VolKnob is a tiny Windows tray app that makes your keyboard's volume knob control **only Spotify**.
It hooks Volume Up/Down, uses Raw Input to see which device sent the key, and forwards keys from
every other device to Windows unchanged. Spotify's volume is changed through the Spotify Web API
(moves the in-app slider; needs Premium and your own Client ID from the Spotify developer dashboard,
redirect URI `http://127.0.0.1:47823/callback`) or through the Windows volume mixer (works for everyone).
Requires the .NET 8 Desktop Runtime.

VolKnob is not affiliated with or endorsed by Spotify.

## License

MIT
