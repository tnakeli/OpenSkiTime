// Metadata for the published recordings, not their production dates. Keep the YouTube
// upload timestamp and public duration with each language's ID. Use id: null until published.
export const tutorialGroups = [
  { key: 'prepare', en: 'Prepare the race', fi: 'Kilpailun valmistelu', items: [
    { key: 'fis-event',
      en: { id: '-c5oGkU6y0I', uploaded: '2026-11-26T09:24:19+02:00', seconds: 230, title: 'Setting up a FIS event', about: 'Event and races from the FIS calendar, the course from the FIS homologations, the FIS points list, and entries from regs.fissi.fi or pasted from a spreadsheet.' },
      fi: { id: 'qDWB8bJhQio', uploaded: '2026-11-30T22:05:52+02:00', seconds: 241, title: 'FIS-kilpailutapahtuman perustaminen', about: 'Tapahtuma ja kilpailut FISin kalenterista, rata FISin homologoinneista, FIS-pistelista sekä ilmoittautumiset regs.fissi.fi-palvelusta tai taulukosta liittämällä.' }
    },
    { key: 'start-lists',
      en: { id: 'cBE6D7gNb4k', uploaded: '2026-11-30T22:05:49+02:00', seconds: 82, title: 'Start list and draw', about: 'The FIS standard draw of the first run, draw settings, bibs and moving a racer with a reason.' },
      fi: { id: 'rQhUGUpr3v0', uploaded: '2026-11-30T22:05:52+02:00', seconds: 87, title: 'Lähtölista ja arvonta', about: 'Ensimmäisen kierroksen FIS-arvonta, arvonnan asetukset, numerot ja kilpailijan siirto syyn kanssa.' }
    },
    { key: 'settings',
      en: { id: 'nCa06dRtr5I', uploaded: '2026-11-30T22:05:52+02:00', seconds: 94, title: 'ALGE timing devices, B clock and live timing settings', about: 'API keys, timing devices, the B clock, timing report defaults and live timing keys.' },
      fi: { id: 'jTfEiwt4NlY', uploaded: '2026-11-30T22:05:49+02:00', seconds: 101, title: 'ALGE-laitteiden, B-kellon ja live-ajanoton asetukset', about: 'API-avaimet, ajanottolaitteet, B-kello, ajanottoraportin oletukset ja live timingin avaimet.' }
    }
  ] },
  { key: 'timing', en: 'Timing', fi: 'Ajanotto', items: [
    { key: 'timing-basics',
      en: { id: 'H1rEywN_pYQ', uploaded: '2026-11-30T22:05:44+02:00', seconds: 144, title: 'Ski race timing basics: starts, finishes, DNS and DNF', about: 'Timing the first run: inputs, forerunners, automatic assignment of impulses, DNS and DNF.' },
      fi: { id: 'Fmpl9L_Va7s', uploaded: '2026-11-30T22:05:46+02:00', seconds: 154, title: 'Timing-näkymän peruskäyttö', about: 'Ensimmäisen kierroksen ajanotto: tulot, esiajajat, impulssien automaattinen kohdistus, DNS ja DNF.' }
    },
    { key: 'timing-errors',
      en: { id: 'CVRVT_a6BGg', uploaded: '2026-11-30T22:05:44+02:00', seconds: 111, title: 'Handling timing errors', about: 'A false or missing finish impulse, a racer passing another, holding the finish and a rerun.' },
      fi: { id: 'rZMhXyiiyj4', uploaded: '2026-11-30T22:05:52+02:00', seconds: 120, title: 'Ajanoton virhetilanteet', about: 'Väärä tai puuttuva maaliimpulssi, ohitus radalla, maalin pito ja uusintalasku.' }
    },
    { key: 'disqualification',
      en: { id: 'RQ19301mLlE', uploaded: '2026-12-21T08:18:31+02:00', seconds: 82, title: 'Disqualification (DSQ)', about: 'Disqualifying a racer, cancelling it after a protest, and the gate, reason and gate judge for the referee report.' },
      fi: { id: '21OYeYilkA0', uploaded: '2026-12-21T08:18:45+02:00', seconds: 85, title: 'Hylkäys (DSQ)', about: 'Kilpailijan hylkääminen, hylkäyksen peruminen vastalauseen jälkeen sekä portti, syy ja porttituomari tuomarin raporttiin.' }
    },
    { key: 'second-run',
      en: { id: 'nI2Uu2pggxY', uploaded: '2026-12-21T08:18:44+02:00', seconds: 89, title: 'Second run: start list and timing', about: 'The second run start list by the FIS rules (reversed best 30), timing the run and the final results.' },
      fi: { id: 'U710TyYoxeY', uploaded: '2026-12-21T08:18:55+02:00', seconds: 99, title: 'Toinen kierros: lähtölista ja ajanotto', about: 'Toisen kierroksen lähtölista FISin sääntöjen mukaan (30 parasta käännetyssä järjestyksessä), kierroksen ajanotto ja lopulliset tulokset.' }
    },
    { key: 'timing-training',
      en: { id: 'd4PFHg1gsI0', uploaded: '2026-11-30T22:05:49+02:00', seconds: 111, title: 'Training without a timing device', about: 'Practising with the simulator, without a timing device, and setting training times aside.' },
      fi: { id: 'ne-Huqso__s', uploaded: '2026-11-30T22:05:52+02:00', seconds: 119, title: 'Harjoittelu ilman ajanottolaitetta', about: 'Harjoittelu simulaattorilla ilman ajanottolaitetta ja harjoitusaikojen siirto sivuun.' }
    },
    { key: 'b-clock',
      en: { id: 'NYK9ZK8aE40', uploaded: '2026-11-30T22:05:44+02:00', seconds: 125, title: 'B clock and EET for a missing finish', about: 'The B clock as backup system and the FIS EET for a time missing from system A.' },
      fi: { id: 'Z22xDGmlb8Q', uploaded: '2026-11-30T22:05:49+02:00', seconds: 132, title: 'B-kello ja EET-laskenta', about: 'B-kello varajärjestelmänä ja FISin EET-aika, kun A-järjestelmältä puuttuu aika.' }
    }
  ] },
  { key: 'live', en: 'Live timing', fi: 'Live timing', items: [
    { key: 'live-timing',
      en: { id: 'sco1jvrR-0Y', uploaded: '2026-11-30T22:05:52+02:00', seconds: 102, title: 'Setting up live timing', about: 'Live timing for the announcer, the audience on the internet and FIS Live Timing.' },
      fi: { id: 'nEeX0Xw74rM', uploaded: '2026-11-30T22:05:52+02:00', seconds: 108, title: 'Live timingin asetukset', about: 'Live timing kuuluttajalle, yleisölle internetissä ja FIS Live Timingiin.' }
    },
    { key: 'live-page',
      en: { id: 'KUbSHtiNdco', uploaded: '2026-11-30T22:05:44+02:00', seconds: 80, title: 'Using the live page', about: 'What the audience sees on the live page, on a computer and on a phone.' },
      fi: { id: 'VSQVke1_1As', uploaded: '2026-11-30T22:05:48+02:00', seconds: 83, title: 'Live-sivun käyttö', about: 'Mitä yleisö näkee live-sivulla tietokoneella ja puhelimella.' }
    }
  ] },
  { key: 'reports', en: 'Reports', fi: 'Raportit', items: [
    { key: 'timing-report',
      en: { id: 'ddPNOl3G4R4', uploaded: '2026-11-30T22:05:48+02:00', seconds: 89, title: 'FIS alpine timing report and XML submission', about: 'The FIS timing report: equipment, officials, synchronization, system B and hand times, and sending it to FIS.' },
      fi: { id: 'm9HXeFZaSKg', uploaded: '2026-11-30T22:05:49+02:00', seconds: 100, title: 'FISin ajanottoraportti', about: 'FISin ajanottoraportti: laitteet, toimitsijat, synkronointi, B- ja käsiajat sekä lähetys FISiin.' }
    },
    { key: 'race-reports',
      en: { id: '657K2vm7lMY', uploaded: '2026-11-30T22:05:45+02:00', seconds: 82, title: 'Race reports and PDF Factory', about: 'Results, race points and penalty, race information, FIS XML and the PDF reports.' },
      fi: { id: 'N7RS4A-TL4M', uploaded: '2026-11-30T22:05:44+02:00', seconds: 88, title: 'Kilpailuraportit ja PDF Factory', about: 'Tulokset, kilpailupisteet ja penalty, kilpailun tiedot, FIS XML ja PDF-raportit.' }
    }
  ] }
];
