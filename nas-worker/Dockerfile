FROM python:3.12-slim
WORKDIR /app
COPY worker.py web_admin.py admin.html admin.js /app/
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1
USER 1000:1000
ENTRYPOINT ["python", "/app/worker.py"]
CMD ["serve", "--host", "0.0.0.0", "--backup-dir", "/backups"]
