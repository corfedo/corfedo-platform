/**
 * Repositories of the public demo that the example workspace names, with their IDs in the demo installation, so links from example
 * data open the live repository, code, dependency and security pages. A fresh import of the demo may assign other IDs, which then
 * need updating here.
 */
export type ExampleRepository = { repositoryId: string; name: string };

export const tokio: ExampleRepository = { repositoryId: '1', name: 'tokio-rs/tokio' };
export const hyper: ExampleRepository = { repositoryId: '2', name: 'hyperium/hyper' };
export const axum: ExampleRepository = { repositoryId: '3', name: 'tokio-rs/axum' };
export const reqwest: ExampleRepository = { repositoryId: '4', name: 'seanmonstar/reqwest' };
export const tower: ExampleRepository = { repositoryId: '5', name: 'tower-rs/tower' };
export const tracing: ExampleRepository = { repositoryId: '6', name: 'tokio-rs/tracing' };
export const httpx: ExampleRepository = { repositoryId: '7', name: 'encode/httpx' };
export const starlette: ExampleRepository = { repositoryId: '8', name: 'Kludex/starlette' };
export const fastapi: ExampleRepository = { repositoryId: '9', name: 'fastapi/fastapi' };
export const express: ExampleRepository = { repositoryId: '12', name: 'expressjs/express' };
export const fastify: ExampleRepository = { repositoryId: '13', name: 'fastify/fastify' };
export const axios: ExampleRepository = { repositoryId: '14', name: 'axios/axios' };
export const pino: ExampleRepository = { repositoryId: '16', name: 'pinojs/pino' };
export const gin: ExampleRepository = { repositoryId: '18', name: 'gin-gonic/gin' };
export const okhttp: ExampleRepository = { repositoryId: '21', name: 'lysine-dev/okhttp' };
export const retrofit: ExampleRepository = { repositoryId: '22', name: 'lysine-dev/retrofit' };
export const moshi: ExampleRepository = { repositoryId: '23', name: 'square/moshi' };
export const helm: ExampleRepository = { repositoryId: '33', name: 'helm/helm' };
export const opentofu: ExampleRepository = { repositoryId: '34', name: 'opentofu/opentofu' };
export const kustomize: ExampleRepository = { repositoryId: '35', name: 'kubernetes-sigs/kustomize' };
export const argoCd: ExampleRepository = { repositoryId: '39', name: 'argoproj/argo-cd' };
export const aspnetcore: ExampleRepository = { repositoryId: '40', name: 'dotnet/aspnetcore' };
export const vite: ExampleRepository = { repositoryId: '64', name: 'vitejs/vite' };
export const django: ExampleRepository = { repositoryId: '86', name: 'django/django' };
export const scikitLearn: ExampleRepository = { repositoryId: '94', name: 'scikit-learn/scikit-learn' };
export const caddy: ExampleRepository = { repositoryId: '104', name: 'caddyserver/caddy' };
export const prometheus: ExampleRepository = { repositoryId: '107', name: 'prometheus/prometheus' };
export const traefik: ExampleRepository = { repositoryId: '108', name: 'traefik/traefik' };
export const etcd: ExampleRepository = { repositoryId: '111', name: 'etcd-io/etcd' };
export const springBoot: ExampleRepository = { repositoryId: '113', name: 'spring-projects/spring-boot' };
export const leakcanary: ExampleRepository = { repositoryId: '128', name: 'square/leakcanary' };
export const composeSamples: ExampleRepository = { repositoryId: '132', name: 'android/compose-samples' };
export const nowInAndroid: ExampleRepository = { repositoryId: '133', name: 'android/nowinandroid' };
export const ktor: ExampleRepository = { repositoryId: '138', name: 'ktorio/ktor' };
export const efcore: ExampleRepository = { repositoryId: '153', name: 'dotnet/efcore' };
export const rails: ExampleRepository = { repositoryId: '154', name: 'rails/rails' };
export const faiss: ExampleRepository = { repositoryId: '197', name: 'facebookresearch/faiss' };
export const delta: ExampleRepository = { repositoryId: '209', name: 'delta-io/delta' };

export const payments = [axum, tokio, hyper, tower, tracing, reqwest, fastapi, starlette, httpx, express, fastify, axios, pino];
export const mobile = [okhttp, retrofit, moshi, nowInAndroid, composeSamples, leakcanary, ktor];
export const platform = [kustomize, helm, opentofu, argoCd, prometheus, traefik, caddy, etcd, gin];
export const data = [delta, scikitLearn, faiss, django];
