// Uso das funcionalidades que só a tela percebe (busca rápida, tema escuro, "Para assinar").
// Vai só a chave: o servidor conta por organização e por dia, sem saber quem usou. Uma vez por página aberta.
import { api } from './api.js';
import { EMBED } from './embed.js';

const sent = new Set();

/** Conta o uso de uma funcionalidade do catálogo (ver FeatureCatalog no servidor). Falhas são ignoradas. */
export function trackFeature(feature) {
  if (EMBED || sent.has(feature)) return;
  sent.add(feature);
  api('/usage', { method: 'POST', body: { feature }, redirectOn401: false }).catch(() => {});
}
