# FastVRecorder

**v0.0.6** — [Muudatused](CHANGELOG.md)

**Eesti** · [English](README.md) · [Русский](README.ded.md) · [日本語](README.ja.md)

Kompaktne ja kaasaskantav mikrofonisalvestaja Windowsile. Ava → sea → unusta → salvesta.
Üks kiirklahv, sinu hääl, ei midagi muud.

## Funktsioonid

- **Salvesta kõikjalt:** vajuta `Alt + 0`, et alustada või lõpetada, ka siis, kui aken on süsteemisalves.
- **Kuula uuesti:** `Ctrl + Alt + L` avab ja esitab viimase salvestuse sinu vaike-esitajas.
- **Sinu heli, sinu failid:** WAV või MP3 (kui Windowsi kodeerija on saadaval), ajatempli- või järjekorranumbriga nimed ja valitav väljundkaust.
- **Mõeldud katkestusteks:** taastatavad osalised failid, perioodilised kettakontrollpunktid ja pikkade salvestuste tükeldamine.
- **Kohanda enda järgi:** globaalsed ja kohalikud kiirklahvid, helisignaalid, mikrofoni valik ja valikuline Windowsi autostart.
- **Üks kompaktne aken:** salvestamine, ajalugu, taasesitus, otseteed ja seaded vintage-teemadega ning 33 kasutajaliidese keeles.
- **Kaasaskantav ja privaatne:** kohalikud seaded, installerita, administraatoriõigusi ei nõuta, pilve ega telemeetriat ei ole.

## Kiirkäivitus

1. Hangi kaasaskantav build [Releases](https://github.com/vacterro/FastVRecorder/releases) lehelt, kui see on saadaval, või ehita allikast allpool.
2. Paki kaust lahti ja käivita `FastVRecorder.exe`.
3. Vali **Seadetes** mikrofon ja salvestuskaust.
4. Vajuta salvestamiseks **Alt + 0**. Salvestamiseks vajuta uuesti. Sulge aken, et juhtnupud jääksid süsteemisalve.

> Vaikimisi: 48 kHz mono, 16-bit PCM WAV. Kasuta **Seaded → Salvestamine → Testi mikrofoni**, et sisendsignaali kontrollida.

## Ehitus allikast

Arenduseks on vaja Windows 10/11 x64 ja .NET 10 SDK-d.

```powershell
.\scripts\Publish.ps1
.\scripts\Package.ps1
```

Iseseisev kaasaskantav build luuakse kausta `dist\FastVRecorder`; `Package.ps1` kontrollib iga faili
`publish-manifest.json` vastu ning kirjutab korratava väljalaske-ZIP-i ja SHA-256 kontrollsumma
kausta `release\`. Avaldatud build ei vaja eraldi .NET runtime'i paigaldust.

## Dokumentatsioon

[Kasutusjuhend ja tõrkeotsing](docs/USER_GUIDE.md) · [Arhitektuur](docs/ARCHITECTURE.md) · [Vastuvõtt ja testimine](docs/ACCEPTANCE.md) · [Teekaart](docs/ROADMAP.md) · [Muudatused](CHANGELOG.md)
