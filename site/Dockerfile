FROM python:3.12-slim
WORKDIR /srv
COPY server.py layout.html signin.html ./
COPY pages ./pages
COPY assets ./assets
LABEL app=gameboundaries-site
USER nobody
EXPOSE 8080
CMD ["python", "server.py"]
