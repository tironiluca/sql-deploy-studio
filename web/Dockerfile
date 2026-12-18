FROM node:20-alpine AS build
WORKDIR /app
COPY package.json .
RUN npm install
COPY . .
RUN npm run build

FROM nginx:alpine
COPY --from=build /app/dist /usr/share/nginx/html
RUN printf '\nserver {\n  listen 80;\n  server_name _;\n  root /usr/share/nginx/html;\n  location / { try_files $uri /index.html; }\n  location /api/ { proxy_pass http://api:8080/; }\n  location = /mcp { proxy_pass http://api:8080/mcp; }\n  location /hubs/ { proxy_pass http://api:8080/; proxy_http_version 1.1; proxy_set_header Upgrade $http_upgrade; proxy_set_header Connection "Upgrade"; }\n}\n' > /etc/nginx/conf.d/default.conf
