FROM python:3.13-alpine

WORKDIR /fixture

COPY fixture.py acceptance.py network_probe.py /fixture/

RUN apk add --no-cache openssl \
    && addgroup -S fixture \
    && adduser -S -G fixture fixture \
    && chown -R fixture:fixture /fixture

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1

CMD ["python", "/fixture/fixture.py", "upstream"]
