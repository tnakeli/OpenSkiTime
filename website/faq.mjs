// One source for the visible FAQ and its FAQPage structured data, so search and answer engines read the same text visitors do.
export function questions(showAi) {
  const faq = {
    en: [
      ['What is OpenSkiTime?', 'OpenSkiTime is free, open-source timing and results software for alpine ski races. It runs on Windows and covers the race office from registration and start lists to timing, classification, FIS results, PDF reports and live results.'],
      ['Can I time a club ski race with several classes?', 'Yes. In a Club race, import entries from a spreadsheet, arrange classes in start blocks and draw each block or sort it by points. The start list can mix classes while rankings stay separate.'],
      ['Is OpenSkiTime free?', 'Yes. OpenSkiTime is released under the MIT license. The application, the live timing server and the source code are free to use, change and share.'],
      ['Which timing devices does OpenSkiTime support?', 'OpenSkiTime supports ALGE TIMY2 and TIMY3 over USB in PC Timer mode, ALGE MT1 over a USB or serial COM port, and ALGE Results online. The Windows package includes the Timy USB driver installer and library. You can practise offline with the simulator.'],
      ['Does OpenSkiTime work without an internet connection?', 'Yes. Registration, start lists, timing and result preparation work offline on the race computer. FIS lookups, weather and cloud live publishing are optional online features.'],
      ['Can OpenSkiTime produce FIS results?', 'OpenSkiTime calculates run times, rankings, race points and the FIS penalty, and exports TD-approved results XML and a separate timing report. You can submit either file to FIS or use test mode to send it for validation without storage.'],
      ['Can spectators follow results live?', 'Yes. Ask the organizer for the race link. Local shows unofficial results on the race computer. Online viewing requires a server and a publisher key arranged by the organizer. Timing continues if the connection fails.'],
      ['Is OpenSkiTime ready for official races?', 'In December 2026, OpenSkiTime ran as system B alongside the main timing at FIS races in Levi and Pyhätunturi, Finland. Keep the main timing system in place during the 2026/27 season. Do not rely on OpenSkiTime alone.']
    ],
    fi: [
      ['Mikä OpenSkiTime on?', 'OpenSkiTime on ilmainen avoimen lähdekoodin ajanotto- ja tulospalveluohjelma alppihiihtokilpailuihin. Se toimii Windowsissa ja kattaa kilpailutoimiston työt ilmoittautumisista ja lähtölistoista ajanottoon, tuloksiin, FIS-raportointiin, PDF-tulosteisiin ja live-tuloksiin.'],
      ['Voiko seurakilpailussa olla useita sarjoja?', 'Kyllä. Valitse Club, tuo osallistujat taulukosta ja järjestä sarjat lähtölohkoiksi. Voit arpoa lohkon tai järjestää sen pisteiden mukaan. Lähtölista on yhteinen ja tulokset sarjakohtaiset.'],
      ['Onko OpenSkiTime ilmainen?', 'Kyllä. OpenSkiTime on julkaistu MIT-lisenssillä. Ohjelmaa, live-tulospalvelinta ja lähdekoodia saa käyttää, muokata ja jakaa vapaasti.'],
      ['Mitä ajanottolaitteita OpenSkiTime tukee?', 'ALGE TIMY2 ja TIMY3 toimivat USB-liitännällä PC Timer -tilassa. ALGE MT1 käyttää USB- tai sarjaliitännän COM-porttia. ALGE Results vaatii internetyhteyden. Windows-paketti sisältää Timyn USB-ajurin asennusohjelman ja USB-kirjaston. Simulaattorilla voi harjoitella ilman verkkoyhteyttä.'],
      ['Toimiiko OpenSkiTime ilman internetyhteyttä?', 'Kyllä. Ilmoittautumiset, lähtölistat, ajanotto ja tulosten valmistelu toimivat kilpailukoneella ilman verkkoyhteyttä. FIS-haut, sääennusteet ja live-tulosten julkaisu pilveen ovat valinnaisia.'],
      ['Tuottaako OpenSkiTime FIS-tulokset?', 'OpenSkiTime laskee laskuajat, sijoitukset, kilpailupisteet ja FIS-penaltyn sekä vie TD:n hyväksymät FIS XML -tulokset ja alppiajanoton raportin. Tulokset ja ajanottoraportti lähetetään FIS:lle ohjelmasta, ja testitilassa FIS tarkistaa tiedoston tallentamatta sitä.'],
      ['Voiko kilpailua seurata livenä?', 'Kyllä. Pyydä kisalinkki järjestäjältä. Paikallinen näkymä näyttää epäviralliset tulokset kilpailukoneella. Verkkojulkaisuun järjestäjä tarvitsee palvelimen ja julkaisuavaimen. Ajanotto jatkuu, vaikka yhteys katkeaisi.'],
      ['Onko OpenSkiTime valmis virallisiin kilpailuihin?', 'Joulukuussa 2026 OpenSkiTime toimi B-järjestelmänä varsinaisen ajanoton rinnalla Levin ja Pyhätunturin FIS-kilpailuissa. Pidä varsinainen ajanotto käytössä koko kauden 2026/27 ajan. Älä käytä OpenSkiTimeä ainoana ajanottona.']
    ]
  };
  if (showAi) {
    faq.en.push(['Can I use an AI assistant during a race?', 'Yes. In Settings → AI control you can let a local client read the open race. Changes require separate access. While a racer is on course, only the operator in OpenSkiTime can leave Timing, stop capture or change runs. A cloud assistant needs internet access. You can run the race offline without AI.']);
    faq.fi.push(['Voinko käyttää tekoälyä kilpailun aikana?', 'Kyllä. Voit antaa samalla koneella toimivalle ohjelmalle lukuoikeuden kohdassa Settings → AI control. Muutoksiin tarvitaan erillinen lupa. Kun laskija on radalla, vain ajanottaja voi poistua ajanotosta, pysäyttää sen tai vaihtaa kierrosta OpenSkiTimessa. Pilvipalvelua käyttävä avustaja tarvitsee verkkoyhteyden. Kilpailun voi hoitaa ilman tekoälyä ja verkkoyhteyttä.']);
  }
  return faq;
}
