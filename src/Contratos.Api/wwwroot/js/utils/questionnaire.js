// Questionário guiado no navegador: as mesmas regras do servidor (Domain/Templates/Questionnaire.cs), para a tela
// mostrar e esconder perguntas enquanto a pessoa responde. Quem decide no fim é o servidor.

export const YES = 'Sim';
export const NO = 'Não';

/** Texto para comparar respostas: sem acento, sem diferença de maiúsculas e com espaços simples. */
export const fold = (s) => (s ?? '').normalize('NFD').replace(/[̀-ͯ]/g, '').trim().replace(/\s+/g, ' ').toLowerCase();

/** Sim/Não escrito de vários jeitos; null quando não é nenhum dos dois. */
export function parseYesNo(value) {
  const f = fold(value);
  if (['sim', 's', 'true', 'yes', '1'].includes(f)) return true;
  if (['nao', 'n', 'false', 'no', '0'].includes(f)) return false;
  return null;
}

/**
 * A condição bate? Com resposta esperada: precisa ser essa. Sem: basta estar preenchida (num Sim/Não, com Sim).
 * @param {{type: string}|undefined} variable
 */
export function matches(variable, value, expected) {
  if (!value || !String(value).trim()) return false;
  if (!expected || !expected.trim()) return variable?.type !== 'YesNo' || parseYesNo(value) === true;
  if (variable?.type === 'YesNo') {
    const answer = parseYesNo(value);
    return answer !== null && parseYesNo(expected) === answer;
  }
  return fold(value) === fold(expected);
}

/** Perguntas que aparecem com estas respostas; a condição só vale sobre um dado de uma pergunta visível antes. */
export function visibleQuestions(questions, variables, values) {
  const byKey = new Map(variables.map((v) => [v.key, v]));
  const asked = new Set();
  const visible = [];
  for (const q of questions) {
    const c = q.showIf;
    if (c && !(asked.has(c.key) && matches(byKey.get(c.key), values[c.key], c.answer))) continue;
    visible.push(q);
    for (const k of q.keys) asked.add(k);
  }
  return visible;
}

/** Chaves que fazem parte do contrato: as das perguntas visíveis e as que não estão em pergunta nenhuma. */
export function activeKeys(questionnaire, variables, values) {
  if (!questionnaire) return new Set(variables.map((v) => v.key));
  const inQuestions = new Set(questionnaire.questions.flatMap((q) => q.keys));
  const active = new Set(visibleQuestions(questionnaire.questions, variables, values).flatMap((q) => q.keys));
  for (const v of variables) if (!inQuestions.has(v.key)) active.add(v.key);
  return active;
}

/** Chaves usadas em alguma condição: mudar a resposta delas mostra ou esconde perguntas. */
export const conditionKeys = (questionnaire) => new Set((questionnaire?.questions ?? []).map((q) => q.showIf?.key).filter(Boolean));

/** "Só se Tem fiador? = Sim", para mostrar a condição de uma pergunta. */
export function describeCondition(condition, variables) {
  if (!condition) return '';
  const v = variables.find((x) => x.key === condition.key);
  const label = v?.label ?? condition.key;
  if (condition.answer) return `${label} = ${condition.answer}`;
  return v?.type === 'YesNo' ? `${label} = ${YES}` : `${label} preenchido`;
}
