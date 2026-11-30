/** A person of the example workspace; `team` names their team's group. */
export type Person = { actorId: string; name: string; email: string; team: Team; title: string };
export type Team = 'Platform' | 'Payments' | 'Mobile' | 'Data' | 'Security';

export const maya: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000001',
  name: 'Maya Okonkwo',
  email: 'maya.okonkwo@acme.example',
  team: 'Platform',
  title: 'Head of platform engineering',
};
export const daniel: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000002',
  name: 'Daniel Reyes',
  email: 'daniel.reyes@acme.example',
  team: 'Platform',
  title: 'Staff engineer',
};
export const priya: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000003',
  name: 'Priya Raman',
  email: 'priya.raman@acme.example',
  team: 'Security',
  title: 'Security lead',
};
export const tomasz: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000004',
  name: 'Tomasz Wierzbicki',
  email: 'tomasz.wierzbicki@acme.example',
  team: 'Payments',
  title: 'Engineering manager',
};
export const aiko: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000005',
  name: 'Aiko Tanaka',
  email: 'aiko.tanaka@acme.example',
  team: 'Mobile',
  title: 'Android engineer',
};
export const lukas: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000006',
  name: 'Lukas Becker',
  email: 'lukas.becker@acme.example',
  team: 'Payments',
  title: 'Backend engineer',
};
export const fatima: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000007',
  name: 'Fatima Al-Sayed',
  email: 'fatima.al.sayed@acme.example',
  team: 'Data',
  title: 'Data engineer',
};
export const jonas: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000008',
  name: 'Jonas Lindqvist',
  email: 'jonas.lindqvist@acme.example',
  team: 'Platform',
  title: 'Site reliability engineer',
};
export const grace: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000009',
  name: 'Grace Mensah',
  email: 'grace.mensah@acme.example',
  team: 'Payments',
  title: 'Backend engineer',
};
export const mateo: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-00000000000a',
  name: 'Mateo Silva',
  email: 'mateo.silva@acme.example',
  team: 'Mobile',
  title: 'iOS engineer',
};
export const hannah: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-00000000000b',
  name: 'Hannah Kowalczyk',
  email: 'hannah.kowalczyk@acme.example',
  team: 'Security',
  title: 'Application security engineer',
};
export const rahul: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-00000000000c',
  name: 'Rahul Desai',
  email: 'rahul.desai@acme.example',
  team: 'Data',
  title: 'Machine learning engineer',
};
export const sofia: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-00000000000d',
  name: 'Sofia Petrova',
  email: 'sofia.petrova@acme.example',
  team: 'Platform',
  title: 'Developer experience engineer',
};
export const ethan: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-00000000000e',
  name: 'Ethan Clarke',
  email: 'ethan.clarke@acme.example',
  team: 'Payments',
  title: 'Frontend engineer',
};
export const amara: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-00000000000f',
  name: 'Amara Nwosu',
  email: 'amara.nwosu@acme.example',
  team: 'Mobile',
  title: 'Engineering manager',
};
export const kenji: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000010',
  name: 'Kenji Watanabe',
  email: 'kenji.watanabe@acme.example',
  team: 'Data',
  title: 'Analytics engineer',
};
export const elena: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000011',
  name: 'Elena García',
  email: 'elena.garcia@acme.example',
  team: 'Platform',
  title: 'Site reliability engineer',
};
export const oliver: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000012',
  name: 'Oliver Bennett',
  email: 'oliver.bennett@acme.example',
  team: 'Payments',
  title: 'Staff engineer',
};
export const zainab: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000013',
  name: 'Zainab Hussain',
  email: 'zainab.hussain@acme.example',
  team: 'Security',
  title: 'Security engineer',
};
export const lars: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000014',
  name: 'Lars Andersen',
  email: 'lars.andersen@acme.example',
  team: 'Data',
  title: 'Data platform lead',
};
export const chloe: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000015',
  name: 'Chloé Martin',
  email: 'chloe.martin@acme.example',
  team: 'Mobile',
  title: 'Android engineer',
};
export const wei: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000016',
  name: 'Wei Zhang',
  email: 'wei.zhang@acme.example',
  team: 'Platform',
  title: 'Backend engineer',
};
export const isabela: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000017',
  name: 'Isabela Costa',
  email: 'isabela.costa@acme.example',
  team: 'Payments',
  title: 'Product engineer',
};
export const noah: Person = {
  actorId: 'a0c0ffee-0000-4000-8000-000000000018',
  name: 'Noah Fischer',
  email: 'noah.fischer@acme.example',
  team: 'Data',
  title: 'Data engineer',
};

/** The 24 people the example lists show, of the workspace's 1,412 members. */
export const people: readonly Person[] = [
  maya,
  daniel,
  priya,
  tomasz,
  aiko,
  lukas,
  fatima,
  jonas,
  grace,
  mateo,
  hannah,
  rahul,
  sofia,
  ethan,
  amara,
  kenji,
  elena,
  oliver,
  zainab,
  lars,
  chloe,
  wei,
  isabela,
  noah,
];

export const memberCount = 1412;
