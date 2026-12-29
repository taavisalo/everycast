FROM node:24-alpine
WORKDIR /app
COPY package.json ./
COPY src ./src
ENV HOST=0.0.0.0
USER node
EXPOSE 8787
CMD ["node", "src/server.js"]
