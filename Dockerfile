FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/Ayakta.Web/Ayakta.Web.csproj src/Ayakta.Web/
RUN dotnet restore src/Ayakta.Web
COPY src/ src/
RUN dotnet publish src/Ayakta.Web -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
RUN mkdir /data && chown app:app /data
USER app
ENV ASPNETCORE_URLS=http://+:8080 \
    ConnectionStrings__Default="Data Source=/data/ayakta.db"
VOLUME /data
EXPOSE 8080
ENTRYPOINT ["dotnet", "Ayakta.Web.dll"]
