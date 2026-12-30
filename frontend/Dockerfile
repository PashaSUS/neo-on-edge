FROM node:22-alpine AS build
WORKDIR /frontend

ARG VITE_CONTRACT_ACCOUNT=swap.neo
ARG VITE_API_BASE_URL=/api
ARG VITE_ALCOR_ENDPOINT=https://wax.alcor.exchange
ARG VITE_HUB_URL=/hub
ENV VITE_CONTRACT_ACCOUNT=$VITE_CONTRACT_ACCOUNT
ENV VITE_API_BASE_URL=$VITE_API_BASE_URL
ENV VITE_ALCOR_ENDPOINT=$VITE_ALCOR_ENDPOINT
ENV VITE_HUB_URL=$VITE_HUB_URL

COPY frontend/package*.json ./
RUN npm ci

COPY frontend/ ./
RUN npm run build

FROM nginx:1.28-alpine AS runtime
# The site and the API share one address: /api and /hub are passed on to the backend container.
ENV API_UPSTREAM=http://backend:5000
COPY frontend/nginx.conf.template /etc/nginx/templates/default.conf.template
COPY --from=build /frontend/dist /usr/share/nginx/html
EXPOSE 3000
