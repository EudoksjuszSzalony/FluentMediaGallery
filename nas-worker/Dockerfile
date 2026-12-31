FROM python:3.12-slim
WORKDIR /app
# TrueNAS checkout ACLs can restrict source file modes. Normalize image-only modes.
RUN chmod 0755 /app
COPY --chown=0:0 --chmod=0644 worker.py web_admin.py admin.html admin.js /app/
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1
USER 1000:1000
ENTRYPOINT ["python", "/app/worker.py"]
CMD ["serve", "--host", "0.0.0.0", "--backup-dir", "/backups"]
