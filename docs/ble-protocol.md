# Bluetooth-Einrichtung: Protokoll für die iOS-App

## GATT

| | UUID |
|---|---|
| Service (im Advertisement, Name `Paneo-XXXX`) | `a7e50001-3c1b-4f6e-9d2a-70616e656f00` |
| RX, App → Gerät (write) | `a7e50002-3c1b-4f6e-9d2a-70616e656f00` |
| TX, Gerät → App (notify) | `a7e50003-3c1b-4f6e-9d2a-70616e656f00` |

Kein Pairing im iOS-Sinn, die Verschlüsselung liegt in den Nachrichten.

## QR-Code

`paneo://setup?v=1&n=Paneo-C555&k=<26 Zeichen Base32>` — `k` sind 16 Byte (RFC 4648, ohne Padding).

## Pakete und Nachrichten

Jede Nachricht wird in Pakete geteilt: `[0 = weitere folgen | 1 = letztes][Teil]`.
Paketgröße: `peripheral.maximumWriteValueLength(for: .withoutResponse)`. Höchstens 32 KB je Nachricht.

Eine Nachricht ist `[Typ][Inhalt]`:

| Typ | Inhalt |
|---|---|
| 1 Hello | App: 16 Zufallsbytes. Antwort: 16 Zufallsbytes des Geräts |
| 2 JSON | verschlüsselt |
| 3 Fehler | Klartext: `auth` (falscher Code) oder `closed` (Einrichtung zu). Neu mit Hello beginnen |
| 4 Terminal | verschlüsselte Bytes, beide Richtungen |

## Verschlüsselung

- Schlüssel: HKDF-SHA256, IKM = Code, Salt = App-Nonce ‖ Geräte-Nonce, 32 Byte,
  Info `paneo-ble-v1 app` (App → Gerät) bzw. `paneo-ble-v1 device` (Gerät → App).
- AES-256-GCM, Inhalt = Ciphertext ‖ Tag (16 Byte), AAD = das Typ-Byte.
- Nonce: 4 Nullbytes ‖ Zähler (8 Byte, big endian). Je Richtung ein Zähler ab 0, gemeinsam für Typ 2 und 4.

## Ablauf und Befehle

1. Verbinden, TX abonnieren, Hello senden, Geräte-Nonce empfangen.
2. Anfrage `{"id":1,"cmd":"status","args":{}}`, Antwort `{"id":1,"ok":true,"result":…}` bzw.
   `{"id":1,"ok":false,"error":"…"}`.

| `cmd` | `args` | `result` |
|---|---|---|
| `status` | – | `version, deviceName, fingerprint, configured, pending, connected, workerUrl, grpcEndpoint, interfaces[]` |
| `wifi.scan` | – | `networks[]`: `ssid, signal, security, active` |
| `wifi.set` | `ssid, password?, hidden?, country?` (z. B. `DE`), `wpa3?` | `interfaces[]` |
| `lan.set` | `mode` (`dhcp`/`static`), `address?` (`10.0.0.5/24`), `gateway?`, `dns?[]`, `interface?` | `interfaces[]` |
| `config.set` | `workerUrl?, grpcEndpoint?, grpcDomain?, resolve?, deviceName?, caPem?, reregister?` | wie `status` |
| `term.open` | `cols, rows` | – |
| `term.resize` | `cols, rows` | – |
| `term.close` | – | – |

Bei `config.set` lässt ein fehlendes Feld den Wert stehen, `""` entfernt ihn wieder.

Nach `term.open` läuft das `login` des Systems für `root`: es fragt `Password:`. Ein- und Ausgabe sind
Typ 4. Am Ende kommt `{"event":"term.exit","code":0}`. Nach 10 Minuten ohne Eingabe wird es geschlossen.

## Freigabe aus der App

`status.result.fingerprint` ist der Fingerprint, den das Management unter „Wartet auf Freigabe“ zeigt.
Die am Master angemeldete App kann ihn vergleichen und das Gerät direkt freigeben.

## Swift-Beispiel (Kryptografie und Pakete)

Nicht kompiliert; die Gegenstelle wurde mit einem nachgebauten Client getestet.

```swift
import CryptoKit
import Foundation

struct PaneoSession {
    private let sendKey: SymmetricKey
    private let receiveKey: SymmetricKey
    private var sent: UInt64 = 0
    private var received: UInt64 = 0

    init(code: Data, appNonce: Data, deviceNonce: Data) {
        func derive(_ info: String) -> SymmetricKey {
            HKDF<SHA256>.deriveKey(inputKeyMaterial: SymmetricKey(data: code),
                                   salt: appNonce + deviceNonce,
                                   info: Data(info.utf8), outputByteCount: 32)
        }
        sendKey = derive("paneo-ble-v1 app")
        receiveKey = derive("paneo-ble-v1 device")
    }

    private static func nonce(_ counter: UInt64) throws -> AES.GCM.Nonce {
        var data = Data(count: 4)
        withUnsafeBytes(of: counter.bigEndian) { data.append(contentsOf: $0) }
        return try AES.GCM.Nonce(data: data)
    }

    mutating func seal(type: UInt8, _ plain: Data) throws -> Data {
        let box = try AES.GCM.seal(plain, using: sendKey, nonce: Self.nonce(sent),
                                   authenticating: Data([type]))
        sent += 1
        return Data([type]) + box.ciphertext + box.tag
    }

    mutating func open(_ message: Data) throws -> Data {
        let body = message.dropFirst()
        let box = try AES.GCM.SealedBox(nonce: Self.nonce(received),
                                        ciphertext: body.dropLast(16), tag: body.suffix(16))
        let plain = try AES.GCM.open(box, using: receiveKey, authenticating: message.prefix(1))
        received += 1
        return plain
    }
}

func packets(_ message: Data, size: Int) -> [Data] {
    stride(from: 0, to: message.count, by: size - 1).map { offset in
        let end = min(offset + size - 1, message.count)
        let start = message.startIndex
        return Data([end == message.count ? 1 : 0]) + message[(start + offset)..<(start + end)]
    }
}
```

In der `Info.plist`: `NSBluetoothAlwaysUsageDescription` und für den QR-Scan `NSCameraUsageDescription`.
Für die Terminal-Ansicht eignet sich die Bibliothek SwiftTerm.
