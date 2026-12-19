build-Function:
	dotnet publish -c Release -r linux-x64 -p:PublishAot=true -o ./publish
	mv ./publish/game-responder $(ARTIFACTS_DIR)/bootstrap
	chmod +x $(ARTIFACTS_DIR)/bootstrap
	cp ./bin/Release/net10.0/linux-x64/libglide_rs.so $(ARTIFACTS_DIR)/libglide_rs.so